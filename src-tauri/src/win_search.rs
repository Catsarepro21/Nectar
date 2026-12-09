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
// - Local file search is strictly on-demand, bounded (max depth 3, 120 ms wall-clock budget,
//   60-second in-memory snapshot cache, zero background watchers) across common user folders.

use serde::Serialize;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::{Mutex, OnceLock};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};
use tauri::{AppHandle, Emitter};

const MAX_TAP_MS: u64 = 450;
const FILE_SEARCH_BUDGET_MS: u64 = 120;
const FILE_SEARCH_MAX_DEPTH: usize = 3;
const FILE_SEARCH_MAX_RESULTS: usize = 20;
const FILE_SEARCH_MAX_VISITED: usize = 2500;
const FILE_SEARCH_CACHE_TTL_SECS: u64 = 60;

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

struct CachedFileEntry {
    name_lower: String,
    result: LocalFileResult,
}

struct FileSearchSnapshot {
    captured_at: Instant,
    entries: Vec<CachedFileEntry>,
}

static FILE_CACHE: OnceLock<Mutex<Option<FileSearchSnapshot>>> = OnceLock::new();

fn file_cache() -> &'static Mutex<Option<FileSearchSnapshot>> {
    FILE_CACHE.get_or_init(|| Mutex::new(None))
}

static ENABLED: AtomicBool = AtomicBool::new(false);
static HOOK_ACTIVE: AtomicBool = AtomicBool::new(false);
static HOOK_THREAD_ID: AtomicU32 = AtomicU32::new(0);

struct HookRuntime {
    thread: Option<JoinHandle<()>>,
}

static RUNTIME: OnceLock<Mutex<HookRuntime>> = OnceLock::new();

fn runtime() -> &'static Mutex<HookRuntime> {
    RUNTIME.get_or_init(|| Mutex::new(HookRuntime { thread: None }))
}

#[cfg(windows)]
mod imp {
    use super::*;
    use std::os::windows::process::CommandExt;
    use std::sync::Mutex;
    use windows::Win32::Foundation::{LPARAM, LRESULT, WPARAM};
    use windows::Win32::System::Threading::GetCurrentThreadId;
    use windows::Win32::UI::Input::KeyboardAndMouse::{
        GetAsyncKeyState, SendInput, INPUT, INPUT_0, INPUT_KEYBOARD, KEYBDINPUT,
        KEYEVENTF_KEYUP, VIRTUAL_KEY, VK_CONTROL, VK_MENU, VK_SHIFT,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        CallNextHookEx, GetMessageW, PeekMessageW, PostThreadMessageW, SetWindowsHookExW,
        UnhookWindowsHookEx, HHOOK, KBDLLHOOKSTRUCT, MSG, PM_NOREMOVE, WH_KEYBOARD_LL,
        WM_KEYDOWN, WM_KEYUP, WM_QUIT, WM_SYSKEYDOWN, WM_SYSKEYUP, WM_USER,
    };

    const LLKHF_INJECTED: u32 = 0x0000_0010;
    const VK_MASK_SENTINEL: u16 = 0xFF;
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;

    #[link(name = "user32")]
    extern "system" {
        fn LockWorkStation() -> i32;
    }

    #[link(name = "powrprof")]
    extern "system" {
        fn SetSuspendState(hibernate: u8, force_critical: u8, disable_wake_event: u8) -> u8;
    }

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

    unsafe extern "system" fn keyboard_hook_proc(
        code: i32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        if code >= 0 && ENABLED.load(Ordering::Relaxed) {
            let kb = &*(lparam.0 as *const KBDLLHOOKSTRUCT);
            // Ignore synthetic/injected events (including our own sentinel and launcher shortcuts).
            if (kb.flags.0 & LLKHF_INJECTED) == 0 {
                let msg = wparam.0 as u32;
                let now = Instant::now();
                match msg {
                    WM_KEYDOWN | WM_SYSKEYDOWN => {
                        if let Ok(mut det) = detector().lock() {
                            det.on_key_down(kb.vkCode, now, other_modifiers_held());
                        }
                    }
                    WM_KEYUP | WM_SYSKEYUP => {
                        let triggered = detector()
                            .lock()
                            .map(|mut det| det.on_key_up(kb.vkCode, now))
                            .unwrap_or(false);
                        if triggered {
                            crate::state::record_external_foreground();
                            suppress_start_menu_with_sentinel();
                            if let Ok(guard) = app_slot().lock() {
                                if let Some(app) = guard.as_ref() {
                                    let _ = app.emit("win-key-search-toggle", ());
                                }
                            }
                        }
                    }
                    _ => {}
                }
            }
        }
        CallNextHookEx(Some(HHOOK::default()), code, wparam, lparam)
    }

    pub fn start_hook(app: AppHandle) -> Result<(), String> {
        let mut rt = runtime().lock().map_err(|e| e.to_string())?;
        if let Some(thread) = rt.thread.as_ref() {
            if !thread.is_finished() && HOOK_ACTIVE.load(Ordering::SeqCst) {
                return Ok(());
            }
        }
        if let Some(thread) = rt.thread.take() {
            let _ = thread.join();
        }
        if let Ok(mut slot) = app_slot().lock() {
            *slot = Some(app);
        }
        if let Ok(mut det) = detector().lock() {
            det.reset();
        }
        let (ready_tx, ready_rx) = std::sync::mpsc::sync_channel::<bool>(1);

        let handle = std::thread::Builder::new()
            .name("nectar-win-search-hook".to_string())
            .spawn(move || unsafe {
                let mut msg = MSG::default();
                let _ = PeekMessageW(&mut msg, None, WM_USER, WM_USER, PM_NOREMOVE);
                HOOK_THREAD_ID.store(GetCurrentThreadId(), Ordering::SeqCst);

                let Ok(hook) = SetWindowsHookExW(WH_KEYBOARD_LL, Some(keyboard_hook_proc), None, 0)
                else {
                    HOOK_ACTIVE.store(false, Ordering::SeqCst);
                    HOOK_THREAD_ID.store(0, Ordering::SeqCst);
                    let _ = ready_tx.send(false);
                    return;
                };
                HOOK_ACTIVE.store(true, Ordering::SeqCst);
                ENABLED.store(true, Ordering::SeqCst);
                let _ = ready_tx.send(true);

                while GetMessageW(&mut msg, None, 0, 0).0 > 0 {
                    // Message loop keeps WH_KEYBOARD_LL responsive with zero polling.
                }

                let _ = UnhookWindowsHookEx(hook);
                ENABLED.store(false, Ordering::SeqCst);
                HOOK_ACTIVE.store(false, Ordering::SeqCst);
                HOOK_THREAD_ID.store(0, Ordering::SeqCst);
            })
            .map_err(|e| e.to_string())?;

        if ready_rx.recv() != Ok(true) {
            let _ = handle.join();
            ENABLED.store(false, Ordering::SeqCst);
            if let Ok(mut slot) = app_slot().lock() { *slot = None; }
            return Err("Windows-key search hook could not start".into());
        }
        rt.thread = Some(handle);
        Ok(())
    }

    pub fn stop_hook() {
        let Ok(mut rt) = runtime().lock() else { return; };
        ENABLED.store(false, Ordering::SeqCst);
        let thread = rt.thread.take();
        let tid = HOOK_THREAD_ID.load(Ordering::SeqCst);
        if tid != 0 {
            unsafe {
                let _ = PostThreadMessageW(tid, WM_QUIT, WPARAM(0), LPARAM(0));
            }
        }
        if let Some(handle) = thread {
            let _ = handle.join();
        }
        if let Ok(mut det) = detector().lock() {
            det.reset();
        }
        HOOK_ACTIVE.store(false, Ordering::SeqCst);
        if let Ok(mut slot) = app_slot().lock() { *slot = None; }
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

    pub fn run_power_action(action: &str) -> Result<(), String> {
        match action {
            "lock" => {
                let ok = unsafe { LockWorkStation() };
                if ok == 0 {
                    return Err("LockWorkStation failed".to_string());
                }
                Ok(())
            }
            "sleep" => {
                let ok = unsafe { SetSuspendState(0, 0, 0) };
                if ok == 0 {
                    return Err("SetSuspendState failed".to_string());
                }
                Ok(())
            }
            "restart" => std::process::Command::new("shutdown.exe")
                .args(["/r", "/t", "0"])
                .creation_flags(CREATE_NO_WINDOW)
                .spawn()
                .map(|_| ())
                .map_err(|e| e.to_string()),
            "shutdown" => std::process::Command::new("shutdown.exe")
                .args(["/s", "/t", "0"])
                .creation_flags(CREATE_NO_WINDOW)
                .spawn()
                .map(|_| ())
                .map_err(|e| e.to_string()),
            _ => Err("Unsupported power action".to_string()),
        }
    }
}

#[cfg(not(windows))]
mod imp {
    use super::*;
    pub fn start_hook(_app: AppHandle) -> Result<(), String> {
        ENABLED.store(false, Ordering::SeqCst);
        Ok(())
    }
    pub fn stop_hook() {
        ENABLED.store(false, Ordering::SeqCst);
        HOOK_ACTIVE.store(false, Ordering::SeqCst);
    }
    pub fn open_settings_uri(_uri: &str) -> Result<(), String> {
        Err("Windows Settings URIs are only available on Windows".to_string())
    }
    pub fn run_power_action(_action: &str) -> Result<(), String> {
        Err("System power actions are only available on Windows".to_string())
    }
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
        hook_active: HOOK_ACTIVE.load(Ordering::SeqCst),
    })
}

#[tauri::command]
pub fn get_win_key_search_status() -> WinKeySearchStatus {
    WinKeySearchStatus {
        enabled: ENABLED.load(Ordering::SeqCst),
        hook_active: HOOK_ACTIVE.load(Ordering::SeqCst),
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

const ALLOWED_POWER_ACTIONS: &[&str] = &["lock", "sleep", "restart", "shutdown"];

pub fn is_allowed_power_action(action: &str) -> bool {
    ALLOWED_POWER_ACTIONS.contains(&action)
}

#[tauri::command]
pub fn execute_power_action(action: String) -> Result<(), String> {
    let normalized = action.trim().to_ascii_lowercase();
    if !is_allowed_power_action(&normalized) {
        return Err("Unsupported power action".to_string());
    }
    imp::run_power_action(&normalized)
}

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
        ("Pictures", base.join("Pictures")),
        ("Music", base.join("Music")),
        ("Videos", base.join("Videos")),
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

/// Scores a lowercased file name against a lowercased query using prefix, substring,
/// and compact ordered subsequence matching.
pub fn score_file_match(name_lower: &str, needle_lower: &str) -> Option<u32> {
    if needle_lower.is_empty() {
        return None;
    }
    if name_lower == needle_lower {
        return Some(100);
    }
    if name_lower.starts_with(needle_lower) {
        return Some(88);
    }
    if name_lower.contains(needle_lower) {
        return Some(72);
    }
    let q_chars: Vec<char> = needle_lower.chars().collect();
    if q_chars.len() < 2 {
        return None;
    }
    let mut qi = 0usize;
    let mut first = None;
    let mut last = 0usize;
    for (idx, ch) in name_lower.chars().enumerate() {
        if ch == q_chars[qi] {
            if first.is_none() {
                first = Some(idx);
            }
            last = idx;
            qi += 1;
            if qi == q_chars.len() {
                break;
            }
        }
    }
    if qi != q_chars.len() {
        return None;
    }
    let span = last - first.unwrap_or(0) + 1;
    // Require reasonable density so random scattered letters don't match long filenames.
    if q_chars.len() * 3 < span {
        return None;
    }
    let bonus = ((q_chars.len() * 20) / span.max(1)).min(20) as u32;
    Some(40 + bonus)
}

fn walk_bounded_snapshot(
    dir: &Path,
    folder_label: &str,
    depth: usize,
    deadline: Instant,
    visited: &mut usize,
    out: &mut Vec<CachedFileEntry>,
) {
    if *visited >= FILE_SEARCH_MAX_VISITED || Instant::now() >= deadline {
        return;
    }
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        if *visited >= FILE_SEARCH_MAX_VISITED || Instant::now() >= deadline {
            return;
        }
        *visited += 1;
        let path = entry.path();
        let name = entry.file_name().to_string_lossy().to_string();
        if name.starts_with('.') || name.eq_ignore_ascii_case("desktop.ini") {
            continue;
        }
        let is_dir = entry.file_type().map(|t| t.is_dir()).unwrap_or(false);
        let name_lower = name.to_ascii_lowercase();
        out.push(CachedFileEntry {
            name_lower,
            result: LocalFileResult {
                name: name.clone(),
                path: path.to_string_lossy().to_string(),
                folder: folder_label.to_string(),
                is_dir,
            },
        });
        if is_dir && depth < FILE_SEARCH_MAX_DEPTH && !is_skipped_dir(&name) {
            walk_bounded_snapshot(&path, folder_label, depth + 1, deadline, visited, out);
        }
    }
}

fn query_snapshot(snapshot: &FileSearchSnapshot, needle: &str, cap: usize) -> Vec<LocalFileResult> {
    let mut scored: Vec<(u32, LocalFileResult)> = snapshot
        .entries
        .iter()
        .filter_map(|entry| {
            score_file_match(&entry.name_lower, needle)
                .map(|score| (score, entry.result.clone()))
        })
        .collect();
    scored.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| a.1.name.cmp(&b.1.name)));
    scored.into_iter().take(cap).map(|(_, r)| r).collect()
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
        let now = Instant::now();
        if let Ok(guard) = file_cache().lock() {
            if let Some(ref snap) = *guard {
                if now.saturating_duration_since(snap.captured_at)
                    < Duration::from_secs(FILE_SEARCH_CACHE_TTL_SECS)
                {
                    return query_snapshot(snap, &needle, cap);
                }
            }
        }

        let deadline = Instant::now() + Duration::from_millis(FILE_SEARCH_BUDGET_MS);
        let mut visited = 0usize;
        let mut entries = Vec::new();
        for (label, root) in user_search_roots() {
            walk_bounded_snapshot(&root, label, 0, deadline, &mut visited, &mut entries);
            if visited >= FILE_SEARCH_MAX_VISITED || Instant::now() >= deadline {
                break;
            }
        }
        let snapshot = FileSearchSnapshot {
            captured_at: Instant::now(),
            entries,
        };
        let results = query_snapshot(&snapshot, &needle, cap);
        if let Ok(mut guard) = file_cache().lock() {
            *guard = Some(snapshot);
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
    fn score_file_match_handles_subsequences_and_rejects_noise() {
        assert!(score_file_match("chrome_release_notes.pdf", "chrme").is_some());
        assert!(score_file_match("really_long_unrelated_filename_test.txt", "rnt").is_none());
        assert!(score_file_match("roadmap-notes.md", "xyz").is_none());
        assert_eq!(score_file_match("notes.txt", "notes.txt"), Some(100));
        assert!(
            score_file_match("chrome_notes.pdf", "chrome")
                > score_file_match("chrome_notes.pdf", "chrme")
        );
    }

    #[test]
    fn power_action_allowlist_blocks_unknown_commands() {
        assert!(is_allowed_power_action("lock"));
        assert!(is_allowed_power_action("sleep"));
        assert!(is_allowed_power_action("restart"));
        assert!(is_allowed_power_action("shutdown"));
        assert!(!is_allowed_power_action("format"));
        assert!(!is_allowed_power_action(""));
    }
}
