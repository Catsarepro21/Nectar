//! Bounded, one-shot IPC to the opt-in user-session companion only.
//! Never connects directly to the privileged radio service. File handoff requires native confirmation.
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::time::{Duration, Instant};
use std::process::{Child, Command};
use std::sync::Mutex;
use std::path::PathBuf;
#[cfg(windows)]
use std::os::windows::process::CommandExt;
#[cfg(windows)]
use tokio::io::{AsyncReadExt, AsyncWriteExt};
#[cfg(windows)]
use tokio::net::windows::named_pipe::ClientOptions;
const PIPE: &str = r"\\.\pipe\nekodrop-nectar-v1";
const MAX_RESPONSE: usize = 65536;
const MAX_REQUEST: usize = 32 * 1024;
const MAX_HANDOFF_FILES: usize = 50;
const ERROR_FILE_NOT_FOUND: i32 = 2;
const ERROR_PIPE_BUSY: i32 = 231;
const PIPE_OPEN_RETRY_BUDGET: Duration = Duration::from_millis(400);
const PIPE_OPEN_INITIAL_BACKOFF: Duration = Duration::from_millis(20);
const PIPE_OPEN_MAX_BACKOFF: Duration = Duration::from_millis(80);
const STARTUP_LIVENESS_DEADLINE: Duration = Duration::from_secs(15);
const RAPID_EXIT_THRESHOLD: Duration = Duration::from_secs(2);
const CONFLICT_EXIT_CODE: i32 = 2;
const STANDALONE_CONFLICT_ERROR: &str =
    "Another standalone NekoDrop client is already running. Close it and click Connect to retry.";

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum PipeOpenErrorKind {
    Busy,
    NotFound,
    Other,
}

fn classify_pipe_open_error(err: &std::io::Error) -> PipeOpenErrorKind {
    match err.raw_os_error() {
        Some(ERROR_PIPE_BUSY) => PipeOpenErrorKind::Busy,
        Some(ERROR_FILE_NOT_FOUND) => PipeOpenErrorKind::NotFound,
        _ => match err.kind() {
            std::io::ErrorKind::NotFound => PipeOpenErrorKind::NotFound,
            _ => PipeOpenErrorKind::Other,
        },
    }
}

fn is_retryable_pipe_open_error(err: &std::io::Error) -> bool {
    matches!(
        classify_pipe_open_error(err),
        PipeOpenErrorKind::Busy | PipeOpenErrorKind::NotFound
    )
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum ExchangeError {
    Disconnected,
    Busy,
    Timeout,
    Protocol(String),
    Io(String),
}

impl ExchangeError {
    fn is_disconnected(&self) -> bool {
        matches!(self, ExchangeError::Disconnected)
    }

    fn into_user_message(self) -> String {
        match self {
            ExchangeError::Disconnected => "NekoDrop companion is not connected".into(),
            ExchangeError::Busy => "NekoDrop companion is busy. Retry shortly.".into(),
            ExchangeError::Timeout => "NekoDrop companion timed out".into(),
            ExchangeError::Protocol(msg) | ExchangeError::Io(msg) => msg,
        }
    }
}

fn conflict_backoff_duration(conflict_strikes: u32) -> Duration {
    match conflict_strikes {
        0 | 1 => Duration::from_secs(30),
        2 => Duration::from_secs(60),
        3 => Duration::from_secs(120),
        _ => Duration::from_secs(300),
    }
}

fn is_standalone_conflict_exit(exit_code: Option<i32>, ran_for: Option<Duration>) -> bool {
    if exit_code == Some(CONFLICT_EXIT_CODE) {
        return true;
    }
    exit_code == Some(0) && ran_for.is_some_and(|d| d <= RAPID_EXIT_THRESHOLD)
}

#[derive(Debug)]
struct ManagedSupervisor {
    child: Option<Child>,
    last_spawn: Option<Instant>,
    last_connected: Option<Instant>,
    first_disconnect_at: Option<Instant>,
    conflict_strikes: u32,
    conflict_active: bool,
}

impl ManagedSupervisor {
    const fn new() -> Self {
        Self {
            child: None,
            last_spawn: None,
            last_connected: None,
            first_disconnect_at: None,
            conflict_strikes: 0,
            conflict_active: false,
        }
    }

    fn mark_connected(&mut self, now: Instant) {
        self.last_connected = Some(now);
        self.first_disconnect_at = None;
        self.conflict_strikes = 0;
        self.conflict_active = false;
    }

    fn reset_backoff(&mut self) {
        self.conflict_strikes = 0;
        self.conflict_active = false;
        if self.child.is_none() {
            self.last_spawn = None;
        }
    }

    fn is_live_child_wedged(&mut self, now: Instant) -> bool {
        if self.last_connected.is_some() {
            let since = *self.first_disconnect_at.get_or_insert(now);
            now.saturating_duration_since(since) >= STARTUP_LIVENESS_DEADLINE
        } else if let Some(spawned_at) = self.last_spawn {
            now.saturating_duration_since(spawned_at) >= STARTUP_LIVENESS_DEADLINE
        } else {
            false
        }
    }

    fn record_child_exited(&mut self, exit_code: Option<i32>, now: Instant, manual: bool) {
        let ran_for = self.last_spawn.map(|t| now.saturating_duration_since(t));
        self.child = None;
        self.last_connected = None;
        self.first_disconnect_at = None;
        if manual {
            self.conflict_strikes = 0;
            self.conflict_active = false;
            self.last_spawn = None;
        } else if is_standalone_conflict_exit(exit_code, ran_for) {
            self.conflict_strikes = self.conflict_strikes.saturating_add(1);
            self.conflict_active = true;
        } else {
            self.conflict_active = false;
        }
    }

    fn record_wedged_child_killed(&mut self) {
        self.child = None;
        self.last_spawn = None;
        self.last_connected = None;
        self.first_disconnect_at = None;
        self.conflict_active = false;
    }

    fn check_spawn_cooldown(&self, now: Instant, manual: bool) -> Result<(), String> {
        if manual {
            return Ok(());
        }
        if let Some(last) = self.last_spawn {
            let required = if self.conflict_active {
                conflict_backoff_duration(self.conflict_strikes)
            } else {
                Duration::from_secs(30)
            };
            if now.saturating_duration_since(last) < required {
                if self.conflict_active {
                    return Err(STANDALONE_CONFLICT_ERROR.into());
                }
                return Err(
                    "NekoDrop is starting or another instance is running. Retry shortly.".into(),
                );
            }
        }
        Ok(())
    }

    fn record_spawn_succeeded(&mut self, child: Option<Child>, now: Instant) {
        self.child = child;
        self.last_spawn = Some(now);
        self.last_connected = None;
        self.first_disconnect_at = None;
        self.conflict_active = false;
    }
}

static MANAGED: Mutex<ManagedSupervisor> = Mutex::new(ManagedSupervisor::new());
static IPC_LOCK: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct WireSnapshot { ok: bool, version: u32, capabilities: Vec<String>, state: String, looking: bool, devices: Vec<Peer>, pending_incoming_count: u32 }
#[derive(Serialize, Deserialize)]
pub struct Peer { id: String, name: String, model: String, protocol: String, busy: bool, state: String, progress: f64 }
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CompanionSnapshot { state: String, looking: bool, devices: Vec<Peer>, pending_incoming_count: u32, send_to_supported: bool, send_files_supported: bool }
fn bundled_executable() -> Result<PathBuf, String> {
    let base = std::env::current_exe().map_err(|_| "Cannot locate Nectar")?;
    let directory = base.parent().ok_or("Cannot locate Nectar directory")?.join("companion");
    let executable = directory.join("nekodrop.exe");
    // Only the explicitly packaged adjacent executable, never PATH, downloads or a user-supplied path.
    if !executable.is_file() { return Err("Bundled NekoDrop is missing. Extract the complete Nectar package.".into()); }
    Ok(executable)
}

#[cfg(windows)]
fn ensure_managed_started(manual: bool) -> Result<(), String> {
    if crate::state::SHUTTING_DOWN.load(std::sync::atomic::Ordering::Relaxed) { return Err("Nectar is shutting down".into()); }
    let mut state = MANAGED.lock().map_err(|_| "NekoDrop launcher unavailable")?;
    let now = Instant::now();
    if manual {
        state.reset_backoff();
    }
    let child_status = if let Some(child) = state.child.as_mut() {
        Some(child.try_wait().map_err(|_| "Cannot check NekoDrop process".to_string())?)
    } else {
        None
    };
    match child_status {
        Some(None) => {
            if state.is_live_child_wedged(now) {
                if let Some(mut child) = state.child.take() {
                    let _ = child.kill();
                    let _ = child.wait();
                }
                state.record_wedged_child_killed();
            } else {
                return Ok(());
            }
        }
        Some(Some(status)) => {
            state.record_child_exited(status.code(), now, manual);
        }
        None => {}
    }
    state.check_spawn_cooldown(now, manual)?;
    let executable = bundled_executable()?;
    // Record last_spawn only after Command::spawn succeeds so failed spawns do not trigger cooldown.
    let child = Command::new(&executable)
        .arg("--nectar-bridge")
        .arg("--background")
        .arg("--nectar-managed-parent")
        .arg(std::process::id().to_string())
        .current_dir(executable.parent().ok_or("Missing companion directory")?)
        .creation_flags(0x0800_0000)
        .spawn().map_err(|_| "Could not start bundled NekoDrop".to_string())?;
    state.record_spawn_succeeded(Some(child), Instant::now());
    Ok(())
}

#[cfg(windows)]
async fn open_pipe_with_retry() -> Result<tokio::net::windows::named_pipe::NamedPipeClient, ExchangeError> {
    let deadline = Instant::now() + PIPE_OPEN_RETRY_BUDGET;
    let mut backoff = PIPE_OPEN_INITIAL_BACKOFF;
    loop {
        // SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION: no impersonation of this client.
        match ClientOptions::new().security_qos_flags(0x0011_0000).open(PIPE) {
            Ok(pipe) => return Ok(pipe),
            Err(err) => {
                let kind = classify_pipe_open_error(&err);
                let now = Instant::now();
                if is_retryable_pipe_open_error(&err) && now < deadline {
                    let sleep_for = backoff.min(deadline.saturating_duration_since(now));
                    tokio::time::sleep(sleep_for).await;
                    backoff = (backoff * 2).min(PIPE_OPEN_MAX_BACKOFF);
                    continue;
                }
                return Err(match kind {
                    PipeOpenErrorKind::Busy => ExchangeError::Busy,
                    PipeOpenErrorKind::NotFound | PipeOpenErrorKind::Other => ExchangeError::Disconnected,
                });
            }
        }
    }
}

#[cfg(windows)]
async fn exchange(request: Value) -> Result<Value, ExchangeError> {
    let _guard = tokio::time::timeout(Duration::from_secs(2), IPC_LOCK.lock())
        .await
        .map_err(|_| ExchangeError::Busy)?;
    tokio::time::timeout(Duration::from_secs(6), async {
        let mut pipe = open_pipe_with_retry().await?;
        let mut bytes = serde_json::to_vec(&request)
            .map_err(|_| ExchangeError::Protocol("Invalid request".to_string()))?;
        bytes.push(b'\n');
        if bytes.len() > MAX_REQUEST {
            return Err(ExchangeError::Protocol("Request too large".to_string()));
        }
        pipe.write_all(&bytes)
            .await
            .map_err(|_| ExchangeError::Io("Companion write failed".to_string()))?;
        let mut out = Vec::with_capacity(4096);
        let mut chunk = [0u8; 4096];
        loop {
            let n = pipe
                .read(&mut chunk)
                .await
                .map_err(|_| ExchangeError::Io("Companion read failed".to_string()))?;
            if n == 0 {
                return Err(ExchangeError::Io("Incomplete companion response".into()));
            }
            let end = chunk[..n].iter().position(|&b| b == b'\n');
            let count = end.unwrap_or(n);
            if count > MAX_RESPONSE.saturating_sub(out.len()) {
                return Err(ExchangeError::Protocol("Companion response too large".into()));
            }
            out.extend_from_slice(&chunk[..count]);
            if end.is_some() { break; }
        }
        let response: Value = serde_json::from_slice(&out)
            .map_err(|_| ExchangeError::Protocol("Invalid companion response".to_string()))?;
        if response.get("ok").and_then(Value::as_bool) != Some(true) || response.get("version").and_then(Value::as_u64) != Some(1) {
            return Err(ExchangeError::Protocol("Companion rejected the request or uses an unsupported protocol".into()));
        }
        Ok(response)
    }).await.map_err(|_| ExchangeError::Timeout)?
}
fn clean(s: &str, max: usize) -> String { s.chars().filter(|c| !c.is_control() && !matches!(c, '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}')).take(max).collect() }
fn parse_snapshot(raw: Value) -> Result<CompanionSnapshot, String> {
    let w: WireSnapshot = serde_json::from_value(raw).map_err(|_| "Invalid companion snapshot".to_string())?;
    if !w.ok || w.version != 1 { return Err("Unsupported companion".into()); }
    let mut peers = Vec::new();
    for mut p in w.devices.into_iter().take(64) {
        if p.id.is_empty() || p.id.chars().count() > 256 || p.id.chars().any(char::is_control) || peers.iter().any(|q: &Peer| q.id == p.id) { continue; }
        p.name = clean(&p.name,96); p.model = clean(&p.model,96); p.protocol = clean(&p.protocol,32); p.state = clean(&p.state,32);
        p.progress = if p.progress.is_finite() { p.progress.clamp(0.0,1.0) } else { 0.0 };
        peers.push(p);
    }
    Ok(CompanionSnapshot { state: clean(&w.state,32), looking: w.looking, devices: peers, pending_incoming_count: w.pending_incoming_count.min(64), send_to_supported: w.capabilities.iter().any(|c| c == "send-to"), send_files_supported: w.capabilities.iter().any(|c| c == "send-files") })
}
#[cfg(windows)]
#[tauri::command]
pub async fn companion_snapshot(manual: Option<bool>) -> Result<CompanionSnapshot,String> {
    let is_manual = manual.unwrap_or(false);
    match exchange(json!({"do":"snapshot"})).await {
        Ok(raw) => {
            if let Ok(mut state) = MANAGED.lock() {
                state.mark_connected(Instant::now());
            }
            parse_snapshot(raw)
        }
        Err(first) => {
            // Don't start a second client on protocol, timeout, or busy bridge failures.
            if !first.is_disconnected() {
                return Err(first.into_user_message());
            }
            ensure_managed_started(is_manual)?;
            // The existing panel retry schedule handles cold startup; no new idle polling loop.
            Err("NekoDrop is starting. Reconnecting automatically.".into())
        }
    }
}
#[cfg(windows)]
#[tauri::command]
pub async fn companion_open_send() -> Result<(),String> { exchange(json!({"do":"open-send"})).await.map(|_| ()).map_err(ExchangeError::into_user_message) }
#[cfg(windows)]
#[tauri::command]
pub async fn companion_open_receive() -> Result<(),String> { exchange(json!({"do":"open-receive"})).await.map(|_| ()).map_err(ExchangeError::into_user_message) }
fn validate_handoff_paths(paths: &[String]) -> Result<Vec<String>, String> {
    if paths.is_empty() || paths.len() > MAX_HANDOFF_FILES {
        return Err("Select between 1 and 50 local files".into());
    }
    let mut out = Vec::with_capacity(paths.len());
    let mut seen = std::collections::HashSet::new();
    for raw in paths {
        let p = raw.trim();
        if p.is_empty() || p.len() > 1024 {
            return Err("Invalid file path".into());
        }
        if p.chars().any(|c| c.is_control() || matches!(c, '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}')) {
            return Err("Invalid file path".into());
        }
        if p.starts_with("\\\\") {
            return Err("Network and device paths are not allowed".into());
        }
        let b = p.as_bytes();
        if b.len() < 3 || !b[0].is_ascii_alphabetic() || b[1] != b':' || (b[2] != b'\\' && b[2] != b'/') {
            return Err("Only local absolute file paths are allowed".into());
        }
        if p.split(['\\', '/']).any(|seg| seg == "..") {
            return Err("Path traversal is not allowed".into());
        }
        if seen.insert(p.to_ascii_lowercase()) {
            out.push(p.to_string());
        }
    }
    Ok(out)
}
#[cfg(windows)]
#[tauri::command]
pub async fn companion_send_to(peer: String) -> Result<(),String> {
    if peer.is_empty() || peer.chars().count() > 256 || peer.chars().any(char::is_control) { return Err("Invalid peer".into()); }
    exchange(json!({"do":"send-to","peer":peer})).await.map(|_| ()).map_err(ExchangeError::into_user_message)
}
#[cfg(windows)]
#[tauri::command]
pub async fn companion_send_files(peer: String, paths: Vec<String>) -> Result<(), String> {
    if peer.is_empty() || peer.chars().count() > 256 || peer.chars().any(char::is_control) {
        return Err("Invalid peer".into());
    }
    let validated = validate_handoff_paths(&paths)?;
    #[cfg(windows)]
    for p in &validated {
        let meta = std::fs::symlink_metadata(p).map_err(|_| "Dropped file is unavailable".to_string())?;
        if meta.file_type().is_symlink() || !meta.is_file() {
            return Err("Only regular local files can be sent".into());
        }
    }
    exchange(json!({"do": "send-files", "peer": peer, "paths": validated})).await.map(|_| ()).map_err(ExchangeError::into_user_message)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test] fn validates_snapshot() {
        let s = parse_snapshot(json!({"ok":true,"version":1,"capabilities":["send-to"],"state":"ready","looking":true,"pendingIncomingCount":999,"devices":[{"id":"p","name":"A\u{202e}B","model":"","protocol":"airdrop","busy":true,"state":"sending","progress":1.5}]})).unwrap();
        assert!(s.send_to_supported); assert_eq!(s.pending_incoming_count,64); assert_eq!(s.devices[0].name,"AB"); assert_eq!(s.devices[0].progress,1.0);
    }
    #[test] fn rejects_incorrect_protocol() { assert!(parse_snapshot(json!({"ok":true,"version":99,"capabilities":[],"state":"ready","looking":false,"pendingIncomingCount":0,"devices":[]})).is_err()); }
    #[test] fn filters_invalid_and_duplicate_peers() {
        let s = parse_snapshot(json!({
            "ok": true, "version": 1, "capabilities": ["snapshot"], "state": "ready", "looking": false, "pendingIncomingCount": 0,
            "devices": [
                {"id": "", "name": "Empty", "model": "", "protocol": "airdrop", "busy": false, "state": "", "progress": 0.0},
                {"id": "p1", "name": "Mac\u{0007}Book", "model": "MacBook", "protocol": "airdrop", "busy": true, "state": "sending", "progress": -0.5},
                {"id": "p1", "name": "Duplicate", "model": "MacBook", "protocol": "airdrop", "busy": false, "state": "", "progress": 0.5}
            ]
        })).unwrap();
        assert_eq!(s.devices.len(), 1);
        assert_eq!(s.devices[0].name, "MacBook");
        assert_eq!(s.devices[0].progress, 0.0);
        assert!(!s.send_to_supported);
    }
    #[test]
    fn validates_handoff_paths_and_rejects_unsafe_paths() {
        assert_eq!(
            validate_handoff_paths(&[
                "C:\\Users\\demo\\a.txt".into(),
                "c:\\users\\demo\\a.txt".into(),
                "D:\\docs\\b.pdf".into(),
            ])
            .unwrap()
            .len(),
            2
        );
        assert!(validate_handoff_paths(&[]).is_err());
        assert!(validate_handoff_paths(&["\\\\host\\share\\a.txt".into()]).is_err());
        assert!(validate_handoff_paths(&["C:\\Users\\demo\\..\\other.txt".into()]).is_err());
        assert!(validate_handoff_paths(&["C:\\Users\\demo\\a\u{0007}.txt".into()]).is_err());
        assert!(validate_handoff_paths(&["relative\\a.txt".into()]).is_err());
        let s = parse_snapshot(json!({
            "ok": true,
            "version": 1,
            "capabilities": ["send-to", "send-files"],
            "state": "ready",
            "looking": false,
            "pendingIncomingCount": 0,
            "devices": []
        }))
        .unwrap();
        assert!(s.send_files_supported);
    }

    #[test]
    fn classifies_retryable_pipe_open_errors_and_exchange_categories() {
        let busy = std::io::Error::from_raw_os_error(ERROR_PIPE_BUSY);
        assert_eq!(classify_pipe_open_error(&busy), PipeOpenErrorKind::Busy);
        assert!(is_retryable_pipe_open_error(&busy));

        let not_found_os = std::io::Error::from_raw_os_error(ERROR_FILE_NOT_FOUND);
        assert_eq!(classify_pipe_open_error(&not_found_os), PipeOpenErrorKind::NotFound);
        assert!(is_retryable_pipe_open_error(&not_found_os));

        let not_found_kind = std::io::Error::new(std::io::ErrorKind::NotFound, "missing pipe");
        assert_eq!(classify_pipe_open_error(&not_found_kind), PipeOpenErrorKind::NotFound);
        assert!(is_retryable_pipe_open_error(&not_found_kind));

        let denied = std::io::Error::new(std::io::ErrorKind::PermissionDenied, "denied");
        assert_eq!(classify_pipe_open_error(&denied), PipeOpenErrorKind::Other);
        assert!(!is_retryable_pipe_open_error(&denied));

        assert!(ExchangeError::Disconnected.is_disconnected());
        assert!(!ExchangeError::Busy.is_disconnected());
        assert!(!ExchangeError::Timeout.is_disconnected());
        assert!(!ExchangeError::Protocol("bad".into()).is_disconnected());
        assert!(!ExchangeError::Io("io".into()).is_disconnected());
    }

    #[test]
    fn failed_spawn_does_not_record_last_spawn_or_trigger_cooldown() {
        let mut sup = ManagedSupervisor::new();
        let now = Instant::now();
        // Before any successful spawn, cooldown check passes and last_spawn stays None.
        assert!(sup.last_spawn.is_none());
        assert!(sup.check_spawn_cooldown(now, false).is_ok());

        // Only after record_spawn_succeeded is last_spawn populated and cooldown enforced.
        sup.record_spawn_succeeded(None, now);
        assert!(sup.last_spawn.is_some());
        assert!(sup.check_spawn_cooldown(now + Duration::from_secs(5), false).is_err());
        assert!(sup.check_spawn_cooldown(now + Duration::from_secs(30), false).is_ok());
    }

    #[test]
    fn liveness_deadline_expires_for_cold_start_and_mid_session_wedge() {
        let mut sup = ManagedSupervisor::new();
        let t0 = Instant::now();
        sup.record_spawn_succeeded(None, t0);

        // Cold start: alive within 15s is not wedged; at/after 15s is wedged.
        assert!(!sup.is_live_child_wedged(t0 + Duration::from_secs(14)));
        assert!(sup.is_live_child_wedged(t0 + STARTUP_LIVENESS_DEADLINE));

        // After killing a wedged child, cooldown is cleared so replacement can spawn immediately.
        sup.record_wedged_child_killed();
        assert!(sup.last_spawn.is_none());
        assert!(sup.check_spawn_cooldown(t0 + Duration::from_secs(16), false).is_ok());

        // Mid-session wedge: once connected, 15s deadline starts from first disconnect.
        let t1 = t0 + Duration::from_secs(20);
        sup.record_spawn_succeeded(None, t1);
        sup.mark_connected(t1 + Duration::from_secs(2));
        let disconnect_start = t1 + Duration::from_secs(40);
        assert!(!sup.is_live_child_wedged(disconnect_start));
        assert!(!sup.is_live_child_wedged(disconnect_start + Duration::from_secs(14)));
        assert!(sup.is_live_child_wedged(disconnect_start + STARTUP_LIVENESS_DEADLINE));
    }

    #[test]
    fn conflict_detection_exponential_backoff_and_manual_reset() {
        assert_eq!(conflict_backoff_duration(0), Duration::from_secs(30));
        assert_eq!(conflict_backoff_duration(1), Duration::from_secs(30));
        assert_eq!(conflict_backoff_duration(2), Duration::from_secs(60));
        assert_eq!(conflict_backoff_duration(3), Duration::from_secs(120));
        assert_eq!(conflict_backoff_duration(4), Duration::from_secs(300));
        assert_eq!(conflict_backoff_duration(10), Duration::from_secs(300));

        assert!(is_standalone_conflict_exit(Some(2), Some(Duration::from_secs(10))));
        assert!(is_standalone_conflict_exit(Some(0), Some(Duration::from_millis(500))));
        assert!(is_standalone_conflict_exit(Some(0), Some(Duration::from_secs(2))));
        assert!(!is_standalone_conflict_exit(Some(0), Some(Duration::from_secs(5))));
        assert!(!is_standalone_conflict_exit(Some(1), Some(Duration::from_millis(500))));

        let mut sup = ManagedSupervisor::new();
        let t0 = Instant::now();

        // Strike 1: exit code 2 -> 30s conflict backoff
        sup.record_spawn_succeeded(None, t0);
        sup.record_child_exited(Some(2), t0 + Duration::from_secs(1), false);
        assert!(sup.conflict_active);
        assert_eq!(sup.conflict_strikes, 1);
        let err = sup.check_spawn_cooldown(t0 + Duration::from_secs(29), false).unwrap_err();
        assert_eq!(err, STANDALONE_CONFLICT_ERROR);
        assert!(sup.check_spawn_cooldown(t0 + Duration::from_secs(30), false).is_ok());

        // Strike 2: rapid clean exit within 2s -> 60s conflict backoff
        let t1 = t0 + Duration::from_secs(31);
        sup.record_spawn_succeeded(None, t1);
        sup.record_child_exited(Some(0), t1 + Duration::from_millis(800), false);
        assert_eq!(sup.conflict_strikes, 2);
        assert_eq!(
            sup.check_spawn_cooldown(t1 + Duration::from_secs(59), false).unwrap_err(),
            STANDALONE_CONFLICT_ERROR
        );
        assert!(sup.check_spawn_cooldown(t1 + Duration::from_secs(60), false).is_ok());

        // Manual reconnect resets backoff immediately
        sup.reset_backoff();
        assert!(!sup.conflict_active);
        assert_eq!(sup.conflict_strikes, 0);
        assert!(sup.check_spawn_cooldown(t1 + Duration::from_secs(2), true).is_ok());
    }
}
