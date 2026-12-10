// Optional Windows-key tap search listener + bounded on-demand local file search.
//
// Design invariants:
// - Disabled by default (opt-in via Settings > Dock/Search).
// - When disabled, zero hooks or background threads run.
// - Strictly preserves all standard Windows keyboard shortcuts (Win+E, Win+R, Win+L,
//   Win+D, Win+S, Win+Shift+S, Win+Tab, Win+Arrow, Win+1..9, etc.): any other key pressed
//   while Win is held cancels the tap and passes through natively.
// - Solo Win tap (< 450 ms, no other key, no Ctrl/Alt/Shift held) suppresses the Start Menu
//   by injecting a harmless masked key-up (VK 0xFF sentinel) and emits "win-key-search-toggle".
// - Local file search is strictly on-demand, shallow (max depth 2), bounded to Desktop,
//   Documents, and Downloads, capped at 20 results and an 80 ms wall-clock budget.

use serde::Serialize;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};
use tauri::AppHandle;

const MAX_TAP_MS: u64 = 450;
const FILE_SEARCH_BUDGET_MS: u64 = 80;
const FILE_SEARCH_MAX_DEPTH: usize = 2;
const FILE_SEARCH_MAX_RESULTS: usize = 20;
const FILE_SEARCH_MAX_VISITED: usize = 1500;

/// Pure state machine for distinguishing a solo Windows-key tap from Win+<key> shortcuts.
#[derive(Debug, Default)]
pub struct WinTapDetector {
    win_vk: Option<u32>,
    down_at: Option<Instant>,
    other_key_pressed: bool,
}

impl WinTapDetector {
    pub fn new() -> Self {
        Self::default()
    }

    /// Returns true if the event is a Win key press that starts/continues a potential solo tap.
    pub fn on_key_down(&mut self, vk: u32, now: Instant, other_modifiers_held: bool) -> bool {
        if is_win_vk(vk) {
            if self.win_vk.is_none() {
                self.win_vk = Some(vk);
                self.down_at = Some(now);
                self.other_key_pressed = other_modifiers_held;
            }
            return true;
        }
        if self.win_vk.is_some() {
            // Another key was pressed while Win is held (e.g. Win+E, Win+S, Win+L).
            // Never intercept this shortcut.
            self.other_key_pressed = true;
        }
        false
    }

    /// Returns true ONLY when the Win key is released after a clean solo tap (< MAX_TAP_MS)
    /// with zero other keys or modifiers pressed.
    pub fn on_key_up(&mut self, vk: u32, now: Instant) -> bool {
        if !is_win_vk(vk) {
            return false;
        }
        let was_clean = self.win_vk == Some(vk)
            && !self.other_key_pressed
            && self
                .down_at
                .map(|t| now.saturating_duration_since(t) <= Duration::from_millis(MAX_TAP_MS))
                .unwrap_or(false);
        self.reset();
        was_clean
    }

    pub fn reset(&mut self) {
        self.win_vk = None;
        self.down_at = None;
        self.other_key_pressed = false;
    }
}

fn is_win_vk(vk: u32) -> bool {
    vk == 0x5B || vk == 0x5C // VK_LWIN | VK_RWIN
}

#[derive(Serialize, Clone, Debug)]
#[serde(rename_all = "camelCase")]
pub struct WinKeySearchStatus {
    pub enabled: bool,
    pub hook_active: bool,
}

#[derive(Serialize, Clone, Debug)]
#[serde(rename_all = "camelCase")]
pub struct LocalFileResult {
    pub name: String,
    pub path: String,
    pub folder: String,
    pub is_dir: bool,
}

static ENABLED: AtomicBool = AtomicBool::new(false);
static HOOK_ACTIVE: AtomicBool = AtomicBool::new(false);

#[cfg(windows)]
mod imp {
    use super::*;
    use std::sync::{Mutex, OnceLock};
    use tauri::Emitter;
    use windows::Win32::UI::Input::KeyboardAndMouse::{
        GetAsyncKeyState, SendInput, INPUT, INPUT_0, INPUT_KEYBOARD, KEYBDINPUT,
        KEYEVENTF_KEYUP, VIRTUAL_KEY, VK_CONTROL, VK_MENU, VK_SHIFT,
    };

    const VK_MASK_SENTINEL: u16 = 0xFF;

    static APP_HANDLE: OnceLock<Mutex<Option<AppHandle>>> = OnceLock::new();
    static DETECTOR: OnceLock<Mutex<WinTapDetector>> = OnceLock::new();

    fn app_slot() -> &'static Mutex<Option<AppHandle>> {
        APP_HANDLE.get_or_init(|| Mutex::new(None))
    }

    fn detector() -> &'static Mutex<WinTapDetector> {
        DETECTOR.get_or_init(|| Mutex::new(WinTapDetector::new()))
    }

    fn other_modifiers_held() -> bool {
        unsafe {
            (GetAsyncKeyState(VK_CONTROL.0 as i32) as u16 & 0x8000) != 0
                || (GetAsyncKeyState(VK_MENU.0 as i32) as u16 & 0x8000) != 0
                || (GetAsyncKeyState(VK_SHIFT.0 as i32) as u16 & 0x8000) != 0
        }
    }

    fn suppress_start_menu_with_sentinel() {
        // Inject a harmless unassigned virtual-key tap (0xFF) so Explorer treats the Win release
        // as a chord rather than a solo Start Menu toggle, without triggering any OS shortcut.
        let inputs = [
            INPUT {
                r#type: INPUT_KEYBOARD,
                Anonymous: INPUT_0 {
                    ki: KEYBDINPUT {
                        wVk: VIRTUAL_KEY(VK_MASK_SENTINEL),
                        ..Default::default()
                    },
                },
            },
            INPUT {
                r#type: INPUT_KEYBOARD,
                Anonymous: INPUT_0 {
                    ki: KEYBDINPUT {
                        wVk: VIRTUAL_KEY(VK_MASK_SENTINEL),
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

    /// Lightweight callback invoked from services::keyboard_hook_proc for physical (non-injected) keys.
    /// Returns true if win_search claimed a solo Win key tap.
    pub fn handle_keyboard_event(vk_code: u32, is_down: bool, is_up: bool) -> bool {
        if !ENABLED.load(Ordering::Relaxed) {
            return false;
        }
        let now = Instant::now();
        if is_down {
            if let Ok(mut det) = detector().lock() {
                det.on_key_down(vk_code, now, other_modifiers_held());
            }
            return false;
        }
        if is_up {
            let triggered = detector()
                .lock()
                .map(|mut det| det.on_key_up(vk_code, now))
                .unwrap_or(false);
            if triggered {
                suppress_start_menu_with_sentinel();
                if let Some(app) = app_slot().lock().ok().and_then(|g| g.clone()) {
                    tauri::async_runtime::spawn(async move {
                        let _ = app.emit("win-key-search-toggle", ());
                    });
                }
                return true;
            }
        }
        false
    }

    pub fn start_hook(app: AppHandle) -> Result<(), String> {
        if !crate::services::is_keyboard_hook_installed() {
            ENABLED.store(false, Ordering::SeqCst);
            HOOK_ACTIVE.store(false, Ordering::SeqCst);
            if let Ok(mut slot) = app_slot().lock() {
                *slot = None;
            }
            return Err("Windows-key search hook could not start".into());
        }
        if let Ok(mut slot) = app_slot().lock() {
            *slot = Some(app);
        }
        if let Ok(mut det) = detector().lock() {
            det.reset();
        }
        ENABLED.store(true, Ordering::SeqCst);
        HOOK_ACTIVE.store(true, Ordering::SeqCst);
        Ok(())
    }

    pub fn stop_hook() {
        ENABLED.store(false, Ordering::SeqCst);
        HOOK_ACTIVE.store(false, Ordering::SeqCst);
        if let Ok(mut det) = detector().lock() {
            det.reset();
        }
        if let Ok(mut slot) = app_slot().lock() {
            *slot = None;
        }
    }

    pub fn is_hook_active() -> bool {
        HOOK_ACTIVE.load(Ordering::SeqCst) && crate::services::is_keyboard_hook_installed()
    }

    pub fn open_settings_uri(uri: &str) -> Result<(), String> {
        use windows::core::PCWSTR;
        use windows::Win32::UI::Shell::ShellExecuteW;
        use windows::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;

        let wide_uri: Vec<u16> = uri.encode_utf16().chain(std::iter::once(0)).collect();
        let wide_op: Vec<u16> = "open".encode_utf16().chain(std::iter::once(0)).collect();
        let rc = unsafe {
            ShellExecuteW(
                None,
                PCWSTR(wide_op.as_ptr()),
                PCWSTR(wide_uri.as_ptr()),
                PCWSTR::null(),
                PCWSTR::null(),
                SW_SHOWNORMAL,
            )
        };
        if (rc.0 as isize) <= 32 {
            return Err("Failed to open Windows Settings page".to_string());
        }
        Ok(())
    }
}

#[cfg(not(windows))]
mod imp {
    use super::*;
    pub fn handle_keyboard_event(_vk_code: u32, _is_down: bool, _is_up: bool) -> bool {
        false
    }
    pub fn start_hook(_app: AppHandle) -> Result<(), String> {
        ENABLED.store(false, Ordering::SeqCst);
        HOOK_ACTIVE.store(false, Ordering::SeqCst);
        Ok(())
    }
    pub fn stop_hook() {
        ENABLED.store(false, Ordering::SeqCst);
        HOOK_ACTIVE.store(false, Ordering::SeqCst);
    }
    pub fn is_hook_active() -> bool {
        false
    }
    pub fn open_settings_uri(_uri: &str) -> Result<(), String> {
        Err("Windows Settings URIs are only available on Windows".to_string())
    }
}

pub fn handle_keyboard_event(vk_code: u32, is_down: bool, is_up: bool) -> bool {
    imp::handle_keyboard_event(vk_code, is_down, is_up)
}

pub fn stop() {
    imp::stop_hook();
}

#[tauri::command]
pub fn set_win_key_search_enabled(app: AppHandle, enabled: bool) -> Result<WinKeySearchStatus, String> {
    if enabled {
        imp::start_hook(app)?;
    } else {
        imp::stop_hook();
    }
    Ok(WinKeySearchStatus {
        enabled: ENABLED.load(Ordering::SeqCst),
        hook_active: imp::is_hook_active(),
    })
}

#[tauri::command]
pub fn get_win_key_search_status() -> WinKeySearchStatus {
    WinKeySearchStatus {
        enabled: ENABLED.load(Ordering::SeqCst),
        hook_active: imp::is_hook_active(),
    }
}

#[tauri::command]
pub fn open_native_windows_search() -> Result<(), String> {
    #[cfg(windows)]
    {
        crate::launchers::open_search("windows", None);
        Ok(())
    }
    #[cfg(not(windows))]
    {
        Err("Native Windows Search is only available on Windows".to_string())
    }
}

const ALLOWED_MS_SETTINGS_URIS: &[&str] = &[
    "ms-settings:display",
    "ms-settings:sound",
    "ms-settings:bluetooth",
    "ms-settings:network-wifi",
    "ms-settings:windowsupdate",
    "ms-settings:appsfeatures",
    "ms-settings:privacy",
    "ms-settings:powersleep",
    "ms-settings:personalization-background",
    "ms-settings:taskbar",
    "ms-settings:notifications",
    "ms-settings:storagesense",
];

#[tauri::command]
pub fn open_windows_settings_uri(uri: String) -> Result<(), String> {
    let trimmed = uri.trim();
    if !ALLOWED_MS_SETTINGS_URIS.contains(&trimmed) {
        return Err("Unsupported Windows Settings URI".to_string());
    }
    imp::open_settings_uri(trimmed)
}

fn user_search_roots() -> Vec<(&'static str, PathBuf)> {
    let home = std::env::var_os("USERPROFILE")
        .or_else(|| std::env::var_os("HOME"))
        .map(PathBuf::from);
    let Some(base) = home else {
        return Vec::new();
    };
    [
        ("Desktop", base.join("Desktop")),
        ("Documents", base.join("Documents")),
        ("Downloads", base.join("Downloads")),
    ]
    .into_iter()
    .filter(|(_, p)| p.is_dir())
    .collect()
}

fn is_skipped_dir(name: &str) -> bool {
    name.starts_with('.')
        || matches!(
            name.to_ascii_lowercase().as_str(),
            "node_modules" | "target" | ".git" | "__pycache__" | "dist" | "build" | "venv"
        )
}

fn walk_bounded(
    dir: &Path,
    folder_label: &str,
    needle: &str,
    depth: usize,
    deadline: Instant,
    visited: &mut usize,
    out: &mut Vec<LocalFileResult>,
    limit: usize,
) {
    if out.len() >= limit || *visited >= FILE_SEARCH_MAX_VISITED || Instant::now() >= deadline {
        return;
    }
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        if out.len() >= limit || *visited >= FILE_SEARCH_MAX_VISITED || Instant::now() >= deadline {
            return;
        }
        *visited += 1;
        let path = entry.path();
        let name = entry.file_name().to_string_lossy().to_string();
        if name.starts_with('.') || name.eq_ignore_ascii_case("desktop.ini") {
            continue;
        }
        let is_dir = entry.file_type().map(|t| t.is_dir()).unwrap_or(false);
        if name.to_ascii_lowercase().contains(needle) {
            out.push(LocalFileResult {
                name: name.clone(),
                path: path.to_string_lossy().to_string(),
                folder: folder_label.to_string(),
                is_dir,
            });
        }
        if is_dir && depth < FILE_SEARCH_MAX_DEPTH && !is_skipped_dir(&name) {
            walk_bounded(
                &path,
                folder_label,
                needle,
                depth + 1,
                deadline,
                visited,
                out,
                limit,
            );
        }
    }
}

#[tauri::command]
pub async fn search_local_files(
    query: String,
    limit: Option<usize>,
) -> Result<Vec<LocalFileResult>, String> {
    let needle = query.trim().to_ascii_lowercase();
    if needle.len() < 2 {
        return Ok(Vec::new());
    }
    let cap = limit.unwrap_or(10).clamp(1, FILE_SEARCH_MAX_RESULTS);
    tauri::async_runtime::spawn_blocking(move || {
        let deadline = Instant::now() + Duration::from_millis(FILE_SEARCH_BUDGET_MS);
        let mut visited = 0usize;
        let mut results = Vec::new();
        for (label, root) in user_search_roots() {
            walk_bounded(&root, label, &needle, 0, deadline, &mut visited, &mut results, cap);
            if results.len() >= cap || Instant::now() >= deadline {
                break;
            }
        }
        results
    })
    .await
    .map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn solo_win_tap_triggers_search() {
        let mut det = WinTapDetector::new();
        let t0 = Instant::now();
        assert!(det.on_key_down(0x5B, t0, false));
        assert!(det.on_key_up(0x5B, t0 + Duration::from_millis(120)));
    }

    #[test]
    fn win_plus_e_shortcut_is_never_intercepted() {
        let mut det = WinTapDetector::new();
        let t0 = Instant::now();
        det.on_key_down(0x5B, t0, false);
        det.on_key_down(0x45, t0 + Duration::from_millis(30), false); // 'E'
        det.on_key_up(0x45, t0 + Duration::from_millis(70));
        assert!(!det.on_key_up(0x5B, t0 + Duration::from_millis(110)));
    }

    #[test]
    fn long_win_hold_does_not_trigger() {
        let mut det = WinTapDetector::new();
        let t0 = Instant::now();
        det.on_key_down(0x5B, t0, false);
        assert!(!det.on_key_up(0x5B, t0 + Duration::from_millis(600)));
    }

    #[test]
    fn win_with_shift_held_is_preserved() {
        let mut det = WinTapDetector::new();
        let t0 = Instant::now();
        det.on_key_down(0x5B, t0, true);
        assert!(!det.on_key_up(0x5B, t0 + Duration::from_millis(90)));
    }

    #[test]
    fn win_plus_number_does_not_trigger_and_next_solo_tap_succeeds() {
        let mut det = WinTapDetector::new();
        let t0 = Instant::now();
        det.on_key_down(0x5B, t0, false);
        det.on_key_down(0x31, t0 + Duration::from_millis(20), false); // '1'
        det.on_key_up(0x31, t0 + Duration::from_millis(50));
        assert!(!det.on_key_up(0x5B, t0 + Duration::from_millis(80)));

        // Subsequent clean solo Win tap still triggers after reset.
        let t1 = t0 + Duration::from_millis(200);
        assert!(det.on_key_down(0x5C, t1, false)); // VK_RWIN
        assert!(det.on_key_up(0x5C, t1 + Duration::from_millis(100)));
    }

    #[test]
    fn disabled_win_search_ignores_keyboard_events_and_reports_inactive() {
        stop();
        let status = get_win_key_search_status();
        assert!(!status.enabled);
        assert!(!status.hook_active);
        assert!(!handle_keyboard_event(0x5B, true, false));
        assert!(!handle_keyboard_event(0x5B, false, true));
    }
}
