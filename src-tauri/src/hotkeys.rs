use std::sync::{Mutex, atomic::{AtomicU32, Ordering}};
use serde::Serialize;
use tauri::{AppHandle, Emitter};
use windows::Win32::System::Threading::GetCurrentThreadId;
use windows::Win32::UI::Input::KeyboardAndMouse::{
    RegisterHotKey, UnregisterHotKey, HOT_KEY_MODIFIERS, MOD_ALT, MOD_CONTROL, MOD_NOREPEAT, MOD_SHIFT, MOD_WIN, VK_LCONTROL,
    VK_LMENU, VK_LSHIFT, VK_LWIN, VIRTUAL_KEY,
};
use windows::Win32::UI::WindowsAndMessaging::{GetMessageW, PeekMessageW, PostThreadMessageW, MSG, PM_NOREMOVE, WM_APP, WM_HOTKEY, WM_USER};
use windows::Win32::Foundation::{LPARAM, WPARAM};

const NOTCH_HOTKEY_ID: i32 = 1;
const ORBIT_HOTKEY_ID: i32 = 2;
const RELOAD: u32 = WM_APP + 1;
pub const DEFAULT_ORBIT_HOTKEY: &str = "Ctrl+Alt+Space";

static THREAD_ID: AtomicU32 = AtomicU32::new(0);
static ORBIT_STATUS: Mutex<Option<OrbitHotkeyStatus>> = Mutex::new(None);

#[derive(Clone, Serialize)]
pub struct OrbitHotkeyStatus {
    pub enabled: bool,
    pub shortcut: String,
    pub active_shortcut: Option<String>,
    pub registered: bool,
    pub error: Option<String>,
}

fn modifiers_to_win32(modifiers: &[VIRTUAL_KEY]) -> HOT_KEY_MODIFIERS {
    let mut mods = MOD_NOREPEAT;
    for &m in modifiers {
        mods |= match m {
            VK_LCONTROL => MOD_CONTROL,
            VK_LMENU => MOD_ALT,
            VK_LSHIFT => MOD_SHIFT,
            VK_LWIN => MOD_WIN,
            _ => HOT_KEY_MODIFIERS(0),
        };
    }
    mods
}

fn publish_orbit_status(app: &AppHandle, status: OrbitHotkeyStatus) {
    *ORBIT_STATUS.lock().unwrap_or_else(|e| e.into_inner()) = Some(status.clone());
    let _ = app.emit("orbit-hotkey-status", status);
}

#[tauri::command]
pub fn get_orbit_hotkey_status(app: AppHandle) -> OrbitHotkeyStatus {
    if let Some(status) = ORBIT_STATUS.lock().unwrap_or_else(|e| e.into_inner()).clone() {
        return status;
    }
    let enabled = crate::utils::get_setting_str(&app, "nectar-orbit-hotkey-enabled").is_some_and(|v| v == "true");
    let shortcut = crate::utils::get_setting_str(&app, "nectar-orbit-hotkey")
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| DEFAULT_ORBIT_HOTKEY.to_string());
    OrbitHotkeyStatus {
        enabled,
        shortcut,
        active_shortcut: None,
        registered: false,
        error: None,
    }
}

fn apply(app: &AppHandle, registered: &mut bool) {
    unsafe {
        if *registered {
            let _ = UnregisterHotKey(None, NOTCH_HOTKEY_ID);
            *registered = false;
        }
        let Some(spec) = crate::utils::get_setting_str(app, "nectar-notch-hotkey").filter(|s| !s.trim().is_empty()) else { return };
        let Some((modifiers, key)) = crate::launchers::parse_shortcut(&spec) else {
            crate::diagnostics::log(&format!("hotkey: could not read \"{spec}\""));
            return;
        };
        let mods = modifiers_to_win32(&modifiers);
        match RegisterHotKey(None, NOTCH_HOTKEY_ID, mods, key.0 as u32) {
            Ok(()) => *registered = true,
            Err(e) => crate::diagnostics::log(&format!("hotkey: could not register \"{spec}\": {e}")),
        }
    }
}

fn apply_orbit(app: &AppHandle, registered: &mut bool, active_spec: &mut Option<String>) {
    unsafe {
        let enabled = crate::utils::get_setting_str(app, "nectar-orbit-hotkey-enabled").is_some_and(|v| v == "true");
        let spec = crate::utils::get_setting_str(app, "nectar-orbit-hotkey")
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| DEFAULT_ORBIT_HOTKEY.to_string());

        if !enabled {
            if *registered {
                let _ = UnregisterHotKey(None, ORBIT_HOTKEY_ID);
                *registered = false;
            }
            *active_spec = None;
            publish_orbit_status(app, OrbitHotkeyStatus {
                enabled: false,
                shortcut: spec,
                active_shortcut: None,
                registered: false,
                error: None,
            });
            return;
        }

        let Some((modifiers, key)) = crate::launchers::parse_shortcut(&spec) else {
            let msg = format!("Could not parse Orbit shortcut \"{spec}\".");
            crate::diagnostics::log(&msg);
            publish_orbit_status(app, OrbitHotkeyStatus {
                enabled: true,
                shortcut: spec,
                active_shortcut: active_spec.clone(),
                registered: false,
                error: Some(if let Some(prev) = active_spec.as_deref() {
                    format!("{msg} Keeping \"{prev}\" active.")
                } else {
                    msg
                }),
            });
            return;
        };

        if *registered && active_spec.as_deref() == Some(spec.as_str()) {
            publish_orbit_status(app, OrbitHotkeyStatus {
                enabled: true,
                shortcut: spec.clone(),
                active_shortcut: Some(spec),
                registered: true,
                error: None,
            });
            return;
        }

        let previous = if *registered {
            let _ = UnregisterHotKey(None, ORBIT_HOTKEY_ID);
            *registered = false;
            active_spec.clone()
        } else {
            None
        };

        let mods = modifiers_to_win32(&modifiers);
        match RegisterHotKey(None, ORBIT_HOTKEY_ID, mods, key.0 as u32) {
            Ok(()) => {
                *registered = true;
                *active_spec = Some(spec.clone());
                publish_orbit_status(app, OrbitHotkeyStatus {
                    enabled: true,
                    shortcut: spec.clone(),
                    active_shortcut: Some(spec),
                    registered: true,
                    error: None,
                });
            }
            Err(e) => {
                crate::diagnostics::log(&format!("Orbit shortcut registration failed for \"{spec}\": {e}"));
                let mut restored = None;
                if let Some(prev) = previous {
                    if let Some((prev_mods, prev_key)) = crate::launchers::parse_shortcut(&prev) {
                        if RegisterHotKey(None, ORBIT_HOTKEY_ID, modifiers_to_win32(&prev_mods), prev_key.0 as u32).is_ok() {
                            *registered = true;
                            *active_spec = Some(prev.clone());
                            restored = Some(prev);
                        } else {
                            *active_spec = None;
                        }
                    } else {
                        *active_spec = None;
                    }
                } else {
                    *active_spec = None;
                }
                let error_msg = match restored.as_deref() {
                    Some(prev) => format!("Windows rejected \"{spec}\" (already in use). Keeping \"{prev}\" active."),
                    None => format!("Windows rejected \"{spec}\" because another app or system shortcut already uses it."),
                };
                publish_orbit_status(app, OrbitHotkeyStatus {
                    enabled: true,
                    shortcut: spec,
                    active_shortcut: restored,
                    registered: false,
                    error: Some(error_msg),
                });
            }
        }
    }
}

pub fn start(app: AppHandle) {
    std::thread::spawn(move || unsafe {
        let mut msg = MSG::default();
        let _ = PeekMessageW(&mut msg, None, WM_USER, WM_USER, PM_NOREMOVE);
        THREAD_ID.store(GetCurrentThreadId(), Ordering::SeqCst);
        let mut registered = false;
        let mut orbit_registered = false;
        let mut orbit_active_spec: Option<String> = None;
        apply(&app, &mut registered);
        apply_orbit(&app, &mut orbit_registered, &mut orbit_active_spec);
        while GetMessageW(&mut msg, None, 0, 0).as_bool() {
            match msg.message {
                WM_HOTKEY if msg.wParam.0 == ORBIT_HOTKEY_ID as usize => {
                    let app = app.clone();
                    tauri::async_runtime::spawn(async move { let _ = crate::orbit::open(app).await; });
                }
                WM_HOTKEY if msg.wParam.0 == NOTCH_HOTKEY_ID as usize => {
                    let _ = app.emit("notch-hotkey-toggle", ());
                }
                RELOAD => {
                    apply(&app, &mut registered);
                    apply_orbit(&app, &mut orbit_registered, &mut orbit_active_spec);
                }
                _ => {}
            }
        }
    });
}

pub fn reload() {
    let id = THREAD_ID.load(Ordering::SeqCst);
    if id != 0 {
        unsafe {
            let _ = PostThreadMessageW(id, RELOAD, WPARAM(0), LPARAM(0));
        }
    }
}
