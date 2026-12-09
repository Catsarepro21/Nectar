use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Mutex;

use tauri::{AppHandle, Emitter, Manager, WebviewUrl, WebviewWindow, WebviewWindowBuilder};
use webview2_com::Microsoft::Web::WebView2::Win32::{
    ICoreWebView2Controller, ICoreWebView2_19, ICoreWebView2_3,
    COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW, COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL,
};
use windows_core::Interface;

static OVERLAY_BUILDING: AtomicBool = AtomicBool::new(false);
static OVERLAY_READY: AtomicBool = AtomicBool::new(false);
static OVERLAY_SUSPENDED: AtomicBool = AtomicBool::new(false);
static PENDING_OVERLAY_EVENT: Mutex<Option<(&'static str, serde_json::Value)>> = Mutex::new(None);

unsafe fn set_memory_level_on_controller(controller: &ICoreWebView2Controller, low: bool) {
    let Ok(core) = controller.CoreWebView2() else {
        return;
    };
    let Ok(core) = core.cast::<ICoreWebView2_19>() else {
        return;
    };
    let level = if low {
        COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW
    } else {
        COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL
    };
    let _ = core.SetMemoryUsageTargetLevel(level);
}

unsafe fn set_suspended_on_controller(controller: &ICoreWebView2Controller, suspend: bool) {
    let Ok(core) = controller.CoreWebView2() else {
        return;
    };
    let Ok(core) = core.cast::<ICoreWebView2_3>() else {
        return;
    };

    if suspend {
        let _ = core.TrySuspend(
            &webview2_com::TrySuspendCompletedHandler::create(Box::new(|_, _| Ok(()))),
        );
    } else {
        let _ = core.Resume();
    }
}

#[allow(dead_code)]
pub fn set_memory_level(win: &WebviewWindow, low: bool) {
    let _ = win.with_webview(move |webview| unsafe {
        set_memory_level_on_controller(&webview.controller(), low);
    });
}

#[allow(dead_code)]
pub fn set_suspended(win: &WebviewWindow, suspend: bool) {
    let _ = win.with_webview(move |webview| unsafe {
        set_suspended_on_controller(&webview.controller(), suspend);
    });
}

/// Suspends a hidden WebView2 window to release compositor surfaces and renderer caches.
/// `SetIsVisible(false)` is called before `TrySuspend` as required by WebView2.
pub fn suspend_window(win: &WebviewWindow) {
    if win.label() == "overlay" {
        OVERLAY_SUSPENDED.store(true, Ordering::Release);
    }
    let _ = win.with_webview(|webview| unsafe {
        let controller = webview.controller();
        let _ = controller.SetIsVisible(false);
        set_memory_level_on_controller(&controller, true);
        set_suspended_on_controller(&controller, true);
    });
    let _ = win.hide();
}

/// Resumes a suspended WebView2 window and shows it.
pub fn resume_window(win: &WebviewWindow) {
    if win.label() == "overlay" {
        OVERLAY_SUSPENDED.store(false, Ordering::Release);
    }
    let _ = win.with_webview(|webview| unsafe {
        let controller = webview.controller();
        set_suspended_on_controller(&controller, false);
        set_memory_level_on_controller(&controller, false);
        let _ = controller.SetIsVisible(true);
    });
    let _ = win.show();
}

fn spawn_overlay_window(app: &AppHandle, for_splash: bool) {
    if OVERLAY_BUILDING.swap(true, Ordering::SeqCst) {
        return;
    }

    OVERLAY_READY.store(false, Ordering::Release);
    OVERLAY_SUSPENDED.store(false, Ordering::Release);

    let app = app.clone();
    let url = if for_splash {
        "overlay.html"
    } else {
        "overlay.html?nosplash=1"
    };

    tauri::async_runtime::spawn(async move {
        if app.get_webview_window("overlay").is_none() {
            let built = WebviewWindowBuilder::new(&app, "overlay", WebviewUrl::App(url.into()))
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
                .build();

            if let Ok(ov_win) = built {
                let _ = ov_win.set_ignore_cursor_events(true);
                let overlay_handle = app.clone();
                ov_win.on_window_event(move |e| {
                    if let tauri::WindowEvent::CloseRequested { api, .. } = e {
                        api.prevent_close();
                        crate::commands::restore_taskbar_and_exit(&overlay_handle);
                    }
                });
                crate::services::sync_overlays(&app);
            }
        }
        OVERLAY_BUILDING.store(false, Ordering::SeqCst);
    });
}

/// Ensures the lazy `overlay` window exists and is resumed before emitting HUD or update events.
pub fn ensure_overlay_awake(app: &AppHandle) {
    if let Some(win) = app.get_webview_window("overlay") {
        if OVERLAY_SUSPENDED.load(Ordering::Acquire) || !win.is_visible().unwrap_or(false) {
            resume_window(&win);
        }
        return;
    }

    let for_splash = !crate::state::SPLASH_FINISHED.load(Ordering::Relaxed);
    spawn_overlay_window(app, for_splash);
}

/// Records the latest overlay event while the lazily created `overlay` WebView is still booting,
/// so `overlay_ready` can replay it as soon as listeners are mounted.
pub fn queue_overlay_event_if_initializing<S: serde::Serialize>(
    app: &AppHandle,
    event: &'static str,
    payload: &S,
) {
    if OVERLAY_READY.load(Ordering::Acquire) && app.get_webview_window("overlay").is_some() {
        return;
    }
    if let Ok(value) = serde_json::to_value(payload) {
        if let Ok(mut pending) = PENDING_OVERLAY_EVENT.lock() {
            *pending = Some((event, value));
        }
    }
}

#[tauri::command]
pub fn overlay_ready(app: AppHandle) {
    OVERLAY_READY.store(true, Ordering::Release);
    let pending = PENDING_OVERLAY_EVENT
        .lock()
        .ok()
        .and_then(|mut guard| guard.take());
    if let Some((event, payload)) = pending {
        let _ = app.emit_to("overlay", event, payload);
    }
}
