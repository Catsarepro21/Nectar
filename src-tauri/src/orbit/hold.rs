use super::input::{selected_index, Action, Input, Key};
use super::{build_window, enumerate_entries, pid_for, OrbitEntry};
use serde::Serialize;
use std::sync::{Arc, Mutex, OnceLock};
use std::time::{Duration, Instant};
use tauri::{AppHandle, Emitter, Manager, WebviewWindow};
use tokio::sync::Notify;
use windows::Win32::UI::Input::KeyboardAndMouse::{
    GetAsyncKeyState, VIRTUAL_KEY, VK_CONTROL, VK_ESCAPE, VK_LCONTROL, VK_LMENU, VK_LWIN, VK_MENU,
    VK_RCONTROL, VK_RMENU, VK_RWIN, VK_SHIFT, VK_TAB,
};
use windows::Win32::UI::WindowsAndMessaging::GetForegroundWindow;

const SETTING: &str = "nectar-orbit-alt-tab-enabled";
const LABEL_PREFIX: &str = "orbit-hold-";
const SELECTION_EVENT: &str = "orbit-held-selection";

#[derive(Clone, Copy, PartialEq, Eq)]
enum Phase {
    Holding,
    Committed,
    Cancelled,
}

#[derive(Clone, Copy)]
struct Progress {
    phase: Phase,
    steps: i64,
    revision: u64,
}

#[derive(Clone, Copy, Serialize)]
pub struct Selection {
    index: usize,
    revision: u64,
}

pub(super) struct Session {
    label: String,
    original: isize,
    first_direction: i64,
    entries: OnceLock<Vec<OrbitEntry>>,
    progress: Mutex<Progress>,
    changed: Notify,
}

impl Session {
    fn progress(&self) -> Progress {
        *self
            .progress
            .lock()
            .unwrap_or_else(|error| error.into_inner())
    }

    fn advance(&self, direction: i64) {
        let mut progress = self
            .progress
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        progress.steps = progress.steps.saturating_add(direction);
        progress.revision += 1;
        self.changed.notify_one();
    }

    fn finish(&self, phase: Phase) {
        let mut progress = self
            .progress
            .lock()
            .unwrap_or_else(|error| error.into_inner());
        if progress.phase == Phase::Holding {
            progress.phase = phase;
            self.changed.notify_one();
        }
    }

    pub(super) fn view(&self) -> Option<(&[OrbitEntry], Selection)> {
        let progress = self.progress();
        if progress.phase != Phase::Holding {
            return None;
        }
        let entries = self.entries.get()?;
        Some((entries, self.selection(entries, progress)?))
    }

    fn selection(&self, entries: &[OrbitEntry], progress: Progress) -> Option<Selection> {
        let first_is_current = entries.first().is_some_and(|entry| entry.current);
        let index = selected_index(
            entries.len(),
            first_is_current,
            self.first_direction,
            progress.steps,
        )?;
        Some(Selection {
            index,
            revision: progress.revision,
        })
    }
}

#[derive(Default)]
struct State {
    input: Input,
    session: Option<Arc<Session>>,
    generation: u64,
}

static STATE: Mutex<Option<State>> = Mutex::new(None);

pub(super) fn session_for(label: &str) -> Option<Arc<Session>> {
    if !label.starts_with(LABEL_PREFIX) {
        return None;
    }
    let guard = STATE.lock().unwrap_or_else(|error| error.into_inner());
    let session = guard.as_ref()?.session.as_ref()?;
    (session.label == label).then(|| Arc::clone(session))
}

fn clear_session(session: &Session) {
    let mut guard = STATE.lock().unwrap_or_else(|error| error.into_inner());
    if let Some(state) = guard.as_mut() {
        if state
            .session
            .as_ref()
            .is_some_and(|current| current.label == session.label)
        {
            state.input.clear_hold();
            state.session = None;
        }
    }
}

static ORBIT_ALT_TAB_ENABLED: std::sync::atomic::AtomicBool =
    std::sync::atomic::AtomicBool::new(false);

fn value_is_enabled(value: &serde_json::Value) -> bool {
    value.as_bool() == Some(true) || value.as_str() == Some("true")
}

pub(crate) fn sync_enabled_from_settings(
    settings: &std::collections::HashMap<String, serde_json::Value>,
) {
    let on = settings.get(SETTING).is_some_and(value_is_enabled);
    ORBIT_ALT_TAB_ENABLED.store(on, std::sync::atomic::Ordering::Release);
}

fn enabled(wait: bool) -> Option<bool> {
    if !wait {
        // Never contend on SETTINGS_CACHE inside the low-level keyboard hook.
        return Some(ORBIT_ALT_TAB_ENABLED.load(std::sync::atomic::Ordering::Acquire));
    }
    crate::state::SETTINGS_CACHE.get().and_then(|cache| {
        let cache = cache.lock().ok()?;
        let on = cache.get(SETTING).is_some_and(value_is_enabled);
        ORBIT_ALT_TAB_ENABLED.store(on, std::sync::atomic::Ordering::Release);
        Some(on)
    })
}

fn pressed(key: VIRTUAL_KEY) -> bool {
    // The callback runs before the current key changes the async state. Only
    // query other modifiers in response to a key event.
    (unsafe { GetAsyncKeyState(i32::from(key.0)) } as u16 & 0x8000) != 0
}

fn alt_pressed() -> bool {
    pressed(VK_LMENU) || pressed(VK_RMENU)
}

pub(crate) fn handle_key(
    app: &AppHandle,
    vk: u16,
    down: bool,
    up: bool,
    alt_context: bool,
) -> bool {
    let key = match VIRTUAL_KEY(vk) {
        VK_TAB if down => Key::TabDown {
            eligible: alt_context
                && enabled(false) == Some(true)
                && !pressed(VK_CONTROL)
                && !pressed(VK_LWIN)
                && !pressed(VK_RWIN)
                && !crate::state::CURRENT_FOREGROUND_FULLSCREEN
                    .load(std::sync::atomic::Ordering::Relaxed)
                && !crate::state::SHUTTING_DOWN.load(std::sync::atomic::Ordering::Relaxed),
            reverse: alt_context && pressed(VK_SHIFT),
        },
        VK_TAB if up => Key::TabUp,
        VK_ESCAPE if down => Key::EscapeDown,
        VK_ESCAPE if up => Key::EscapeUp,
        VK_LMENU if up && !pressed(VK_RMENU) => Key::LastAltUp,
        VK_RMENU if up && !pressed(VK_LMENU) => Key::LastAltUp,
        VK_MENU if up => Key::LastAltUp,
        VK_CONTROL | VK_LCONTROL | VK_RCONTROL | VK_LWIN | VK_RWIN if down => {
            Key::OtherModifierDown
        }
        _ => return false,
    };

    let mut guard = STATE.lock().unwrap_or_else(|error| error.into_inner());
    let state = guard.get_or_insert_with(State::default);
    match state.input.handle(key) {
        Action::Pass => false,
        Action::Consume => true,
        Action::Cycle(direction) => {
            if let Some(session) = state.session.as_ref() {
                if session.progress().phase == Phase::Holding {
                    session.advance(direction);
                    return true;
                }
            }
            state.generation += 1;
            let session = Arc::new(Session {
                label: format!("{LABEL_PREFIX}{}", state.generation),
                original: unsafe { GetForegroundWindow().0 as isize },
                first_direction: direction,
                entries: OnceLock::new(),
                progress: Mutex::new(Progress {
                    phase: Phase::Holding,
                    steps: direction,
                    revision: 0,
                }),
                changed: Notify::new(),
            });
            state.session = Some(Arc::clone(&session));
            drop(guard);
            let app = app.clone();
            tauri::async_runtime::spawn(async move { run(app, session).await });
            true
        }
        Action::Commit => {
            if let Some(session) = state.session.as_ref() {
                session.finish(Phase::Committed);
            }
            false
        }
        Action::Cancel { consume } => {
            if let Some(session) = state.session.as_ref() {
                session.finish(Phase::Cancelled);
            }
            consume
        }
    }
}

async fn run(app: AppHandle, session: Arc<Session>) {
    let entries =
        match tokio::time::timeout(Duration::from_secs(10), enumerate_entries(session.original))
            .await
        {
            Ok(entries) if !entries.is_empty() => entries,
            _ => {
                clear_session(&session);
                return;
            }
        };
    let entries = session.entries.get_or_init(|| entries);
    let mut window = None;
    if session.progress().phase == Phase::Holding && alt_pressed() {
        match build_window(&app, &session.label, true) {
            Ok(held) => window = Some(held),
            Err(error) => crate::diagnostics::log(&format!("Orbit could not open: {error}")),
        }
    }

    let opened_at = Instant::now();
    let mut emitted_revision = 0;
    let selection = loop {
        let progress = session.progress();
        match progress.phase {
            Phase::Committed => break session.selection(entries, progress),
            Phase::Cancelled => break None,
            Phase::Holding => {}
        }
        if !alt_pressed()
            || enabled(false) == Some(false)
            || crate::state::SHUTTING_DOWN.load(std::sync::atomic::Ordering::Relaxed)
            || (opened_at.elapsed() > Duration::from_secs(10)
                && window
                    .as_ref()
                    .is_none_or(|held| !held.is_visible().unwrap_or(false)))
        {
            session.finish(Phase::Cancelled);
            continue;
        }
        if progress.revision != emitted_revision {
            if let Some(selection) = session.selection(entries, progress) {
                let _ = app.emit_to(&session.label, SELECTION_EVENT, selection);
            }
            emitted_revision = progress.revision;
        }
        // Wake for key transitions. The deadline is a fail-safe for a missed
        // release on a desktop/session switch and runs only while Alt is held.
        let _ = tokio::time::timeout(Duration::from_millis(150), session.changed.notified()).await;
    };

    if let Some(window) = window {
        let _ = window.hide();
        let _ = window.destroy();
    }
    if let Some(entry) = selection.and_then(|selection| entries.get(selection.index)) {
        if session_for(&session.label).is_some()
            && enabled(true) == Some(true)
            && !crate::state::SHUTTING_DOWN.load(std::sync::atomic::Ordering::Relaxed)
            && pid_for(entry.hwnd) == Some(entry.pid)
        {
            crate::commands::bring_window_forward(entry.hwnd).await;
        }
    }
    clear_session(&session);
}

pub(super) fn show(window: &WebviewWindow, session: &Session) -> Result<Selection, String> {
    let (_, selection) = session.view().ok_or("Orbit activation has ended")?;
    window
        .set_ignore_cursor_events(true)
        .map_err(|error| error.to_string())?;
    window.show().map_err(|error| error.to_string())?;
    Ok(selection)
}

pub(super) fn cancel(session: &Session) {
    session.finish(Phase::Cancelled);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn enabled_fast_path_reads_atomic_without_contending_on_settings_cache() {
        let mut settings = std::collections::HashMap::new();
        settings.insert(SETTING.to_string(), serde_json::json!(true));
        sync_enabled_from_settings(&settings);

        let cache = crate::state::SETTINGS_CACHE
            .get_or_init(|| Mutex::new(std::collections::HashMap::new()));
        let _held = cache.lock().unwrap_or_else(|e| e.into_inner());
        assert_eq!(enabled(false), Some(true));

        settings.insert(SETTING.to_string(), serde_json::json!("false"));
        sync_enabled_from_settings(&settings);
        assert_eq!(enabled(false), Some(false));
    }
}
