//! Bounded, one-shot IPC to the opt-in user-session companion only.
//! Never connects directly to the privileged radio service. File handoff requires native confirmation.
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::time::{Duration, Instant};
use std::process::{Child, Command};
use std::sync::Mutex;
use std::path::PathBuf;
use std::os::windows::process::CommandExt;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::windows::named_pipe::ClientOptions;
const PIPE: &str = r"\\.\pipe\nekodrop-nectar-v1";
const MAX_RESPONSE: usize = 65536;
const MAX_REQUEST: usize = 32 * 1024;
const MAX_HANDOFF_FILES: usize = 50;
static MANAGED: Mutex<(Option<Child>, Option<Instant>)> = Mutex::new((None, None));
static IPC_LOCK: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct WireSnapshot { ok: bool, version: u32, capabilities: Vec<String>, state: String, looking: bool, devices: Vec<Peer>, pending_incoming_count: u32 }
#[derive(Debug, Serialize, Deserialize)]
pub struct Peer { id: String, name: String, model: String, protocol: String, busy: bool, state: String, progress: f64 }
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CompanionSnapshot { state: String, looking: bool, devices: Vec<Peer>, pending_incoming_count: u32, send_to_supported: bool, send_files_supported: bool }
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum CompanionErrorCode {
    MissingHelper,
    Starting,
    Offline,
    Busy,
    Timeout,
    ProtocolMismatch,
    InvalidPaths,
    InvalidPeer,
    DeviceUnavailable,
    ShuttingDown,
    LaunchFailed,
    IoError,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
pub struct CompanionError {
    pub code: CompanionErrorCode,
}

impl CompanionError {
    const fn new(code: CompanionErrorCode) -> Self {
        Self { code }
    }
}

fn map_wire_error(response: &Value) -> CompanionError {
    match response.get("error").and_then(Value::as_str) {
        Some("file-picker-busy") => CompanionError::new(CompanionErrorCode::Busy),
        Some("device-unavailable") => CompanionError::new(CompanionErrorCode::DeviceUnavailable),
        Some("closing") => CompanionError::new(CompanionErrorCode::ShuttingDown),
        Some("invalid-request") => CompanionError::new(CompanionErrorCode::InvalidPaths),
        Some("unsupported-command") => CompanionError::new(CompanionErrorCode::ProtocolMismatch),
        _ => CompanionError::new(CompanionErrorCode::ProtocolMismatch),
    }
}

fn bundled_executable() -> Result<PathBuf, CompanionError> {
    let base = std::env::current_exe().map_err(|_| CompanionError::new(CompanionErrorCode::MissingHelper))?;
    let directory = base
        .parent()
        .ok_or_else(|| CompanionError::new(CompanionErrorCode::MissingHelper))?
        .join("companion");
    let executable = directory.join("nekodrop.exe");
    // Only the explicitly packaged adjacent executable, never PATH, downloads or a user-supplied path.
    if !executable.is_file() {
        return Err(CompanionError::new(CompanionErrorCode::MissingHelper));
    }
    Ok(executable)
}

fn ensure_managed_started() -> Result<(), CompanionError> {
    if crate::state::SHUTTING_DOWN.load(std::sync::atomic::Ordering::Relaxed) {
        return Err(CompanionError::new(CompanionErrorCode::ShuttingDown));
    }
    let mut state = MANAGED
        .lock()
        .map_err(|_| CompanionError::new(CompanionErrorCode::LaunchFailed))?;
    if let Some(child) = state.0.as_mut() {
        match child.try_wait() {
            Ok(None) => return Ok(()),
            Ok(Some(_)) => {}
            Err(_) => return Err(CompanionError::new(CompanionErrorCode::LaunchFailed)),
        }
    }
    state.0 = None;
    if state.1.is_some_and(|last| last.elapsed() < Duration::from_secs(30)) {
        return Err(CompanionError::new(CompanionErrorCode::Starting));
    }
    let executable = bundled_executable()?;
    state.1 = Some(Instant::now());
    let child = Command::new(&executable)
        .arg("--nectar-bridge")
        .arg("--background")
        .arg("--nectar-managed-parent")
        .arg(std::process::id().to_string())
        .current_dir(
            executable
                .parent()
                .ok_or_else(|| CompanionError::new(CompanionErrorCode::MissingHelper))?,
        )
        .creation_flags(0x0800_0000)
        .spawn()
        .map_err(|_| CompanionError::new(CompanionErrorCode::LaunchFailed))?;
    state.0 = Some(child);
    Ok(())
}

async fn exchange(request: Value) -> Result<Value, CompanionError> {
    let _guard = tokio::time::timeout(Duration::from_secs(2), IPC_LOCK.lock())
        .await
        .map_err(|_| CompanionError::new(CompanionErrorCode::Busy))?;
    tokio::time::timeout(Duration::from_secs(6), async {
        // SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION: no impersonation of this client.
        let mut pipe = ClientOptions::new()
            .security_qos_flags(0x0011_0000)
            .open(PIPE)
            .map_err(|_| CompanionError::new(CompanionErrorCode::Offline))?;
        let mut bytes = serde_json::to_vec(&request)
            .map_err(|_| CompanionError::new(CompanionErrorCode::InvalidPaths))?;
        bytes.push(b'\n');
        if bytes.len() > MAX_REQUEST {
            return Err(CompanionError::new(CompanionErrorCode::InvalidPaths));
        }
        pipe.write_all(&bytes)
            .await
            .map_err(|_| CompanionError::new(CompanionErrorCode::IoError))?;
        let mut out = Vec::with_capacity(4096);
        let mut chunk = [0u8; 4096];
        loop {
            let n = pipe
                .read(&mut chunk)
                .await
                .map_err(|_| CompanionError::new(CompanionErrorCode::IoError))?;
            if n == 0 {
                return Err(CompanionError::new(CompanionErrorCode::IoError));
            }
            let end = chunk[..n].iter().position(|&b| b == b'\n');
            let count = end.unwrap_or(n);
            if count > MAX_RESPONSE.saturating_sub(out.len()) {
                return Err(CompanionError::new(CompanionErrorCode::IoError));
            }
            out.extend_from_slice(&chunk[..count]);
            if end.is_some() {
                break;
            }
        }
        let response: Value = serde_json::from_slice(&out)
            .map_err(|_| CompanionError::new(CompanionErrorCode::ProtocolMismatch))?;
        if response.get("ok").and_then(Value::as_bool) != Some(true) {
            return Err(map_wire_error(&response));
        }
        if response.get("version").and_then(Value::as_u64) != Some(1) {
            return Err(CompanionError::new(CompanionErrorCode::ProtocolMismatch));
        }
        Ok(response)
    })
    .await
    .map_err(|_| CompanionError::new(CompanionErrorCode::Timeout))?
}
fn clean(s: &str, max: usize) -> String { s.chars().filter(|c| !c.is_control() && !matches!(c, '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}')).take(max).collect() }
fn parse_snapshot(raw: Value) -> Result<CompanionSnapshot, CompanionError> {
    let w: WireSnapshot = serde_json::from_value(raw)
        .map_err(|_| CompanionError::new(CompanionErrorCode::ProtocolMismatch))?;
    if !w.ok || w.version != 1 {
        return Err(CompanionError::new(CompanionErrorCode::ProtocolMismatch));
    }
    let mut peers = Vec::new();
    for mut p in w.devices.into_iter().take(64) {
        if p.id.is_empty() || p.id.chars().count() > 256 || p.id.chars().any(char::is_control) || peers.iter().any(|q: &Peer| q.id == p.id) { continue; }
        p.name = clean(&p.name,96); p.model = clean(&p.model,96); p.protocol = clean(&p.protocol,32); p.state = clean(&p.state,32);
        p.progress = if p.progress.is_finite() { p.progress.clamp(0.0,1.0) } else { 0.0 };
        peers.push(p);
    }
    Ok(CompanionSnapshot { state: clean(&w.state,32), looking: w.looking, devices: peers, pending_incoming_count: w.pending_incoming_count.min(64), send_to_supported: w.capabilities.iter().any(|c| c == "send-to"), send_files_supported: w.capabilities.iter().any(|c| c == "send-files") })
}
#[tauri::command]
pub async fn companion_snapshot() -> Result<CompanionSnapshot, CompanionError> {
    match exchange(json!({"do":"snapshot"})).await {
        Ok(raw) => parse_snapshot(raw),
        Err(first) => {
            // Don't start a second client on protocol failures or a busy bridge.
            if first.code != CompanionErrorCode::Offline {
                return Err(first);
            }
            ensure_managed_started()?;
            // The existing panel retry schedule handles cold startup; no new idle polling loop.
            Err(CompanionError::new(CompanionErrorCode::Starting))
        }
    }
}
#[tauri::command]
pub async fn companion_open_send() -> Result<(), CompanionError> { exchange(json!({"do":"open-send"})).await.map(|_| ()) }
#[tauri::command]
pub async fn companion_open_receive() -> Result<(), CompanionError> { exchange(json!({"do":"open-receive"})).await.map(|_| ()) }
fn validate_handoff_paths(paths: &[String]) -> Result<Vec<String>, CompanionError> {
    if paths.is_empty() || paths.len() > MAX_HANDOFF_FILES {
        return Err(CompanionError::new(CompanionErrorCode::InvalidPaths));
    }
    let mut out = Vec::with_capacity(paths.len());
    let mut seen = std::collections::HashSet::new();
    for raw in paths {
        let p = raw.trim();
        if p.is_empty() || p.len() > 1024 {
            return Err(CompanionError::new(CompanionErrorCode::InvalidPaths));
        }
        if p.chars().any(|c| c.is_control() || matches!(c, '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}')) {
            return Err(CompanionError::new(CompanionErrorCode::InvalidPaths));
        }
        if p.starts_with("\\\\") {
            return Err(CompanionError::new(CompanionErrorCode::InvalidPaths));
        }
        let b = p.as_bytes();
        if b.len() < 3 || !b[0].is_ascii_alphabetic() || b[1] != b':' || (b[2] != b'\\' && b[2] != b'/') {
            return Err(CompanionError::new(CompanionErrorCode::InvalidPaths));
        }
        if p.split(['\\', '/']).any(|seg| seg == "..") {
            return Err(CompanionError::new(CompanionErrorCode::InvalidPaths));
        }
        if seen.insert(p.to_ascii_lowercase()) {
            out.push(p.to_string());
        }
    }
    Ok(out)
}
#[tauri::command]
pub async fn companion_send_to(peer: String) -> Result<(), CompanionError> {
    if peer.is_empty() || peer.chars().count() > 256 || peer.chars().any(char::is_control) {
        return Err(CompanionError::new(CompanionErrorCode::InvalidPeer));
    }
    exchange(json!({"do":"send-to","peer":peer})).await.map(|_| ())
}
#[tauri::command]
pub async fn companion_send_files(peer: String, paths: Vec<String>) -> Result<(), CompanionError> {
    if peer.is_empty() || peer.chars().count() > 256 || peer.chars().any(char::is_control) {
        return Err(CompanionError::new(CompanionErrorCode::InvalidPeer));
    }
    let validated = validate_handoff_paths(&paths)?;
    #[cfg(windows)]
    for p in &validated {
        let meta = std::fs::symlink_metadata(p)
            .map_err(|_| CompanionError::new(CompanionErrorCode::InvalidPaths))?;
        if meta.file_type().is_symlink() || !meta.is_file() {
            return Err(CompanionError::new(CompanionErrorCode::InvalidPaths));
        }
    }
    exchange(json!({"do": "send-files", "peer": peer, "paths": validated})).await.map(|_| ())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test] fn validates_snapshot() {
        let s = parse_snapshot(json!({"ok":true,"version":1,"capabilities":["send-to"],"state":"ready","looking":true,"pendingIncomingCount":999,"devices":[{"id":"p","name":"A\u{202e}B","model":"","protocol":"airdrop","busy":true,"state":"sending","progress":1.5}]})).unwrap();
        assert!(s.send_to_supported); assert_eq!(s.pending_incoming_count,64); assert_eq!(s.devices[0].name,"AB"); assert_eq!(s.devices[0].progress,1.0);
    }
    #[test] fn rejects_incorrect_protocol() {
        let err = parse_snapshot(json!({"ok":true,"version":99,"capabilities":[],"state":"ready","looking":false,"pendingIncomingCount":0,"devices":[]})).unwrap_err();
        assert_eq!(err.code, CompanionErrorCode::ProtocolMismatch);
    }
    #[test] fn maps_wire_errors_to_structured_codes() {
        assert_eq!(map_wire_error(&json!({"ok": false, "error": "file-picker-busy"})).code, CompanionErrorCode::Busy);
        assert_eq!(map_wire_error(&json!({"ok": false, "error": "device-unavailable"})).code, CompanionErrorCode::DeviceUnavailable);
        assert_eq!(map_wire_error(&json!({"ok": false, "error": "closing"})).code, CompanionErrorCode::ShuttingDown);
        assert_eq!(map_wire_error(&json!({"ok": false, "error": "unsupported-command"})).code, CompanionErrorCode::ProtocolMismatch);
        assert_eq!(map_wire_error(&json!({"ok": false, "error": "invalid-request"})).code, CompanionErrorCode::InvalidPaths);
        assert_eq!(serde_json::to_value(CompanionError::new(CompanionErrorCode::MissingHelper)).unwrap(), json!({"code": "missing_helper"}));
    }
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
        assert_eq!(validate_handoff_paths(&[]).unwrap_err().code, CompanionErrorCode::InvalidPaths);
        assert_eq!(validate_handoff_paths(&["\\\\host\\share\\a.txt".into()]).unwrap_err().code, CompanionErrorCode::InvalidPaths);
        assert_eq!(validate_handoff_paths(&["C:\\Users\\demo\\..\\other.txt".into()]).unwrap_err().code, CompanionErrorCode::InvalidPaths);
        assert_eq!(validate_handoff_paths(&["C:\\Users\\demo\\a\u{0007}.txt".into()]).unwrap_err().code, CompanionErrorCode::InvalidPaths);
        assert_eq!(validate_handoff_paths(&["relative\\a.txt".into()]).unwrap_err().code, CompanionErrorCode::InvalidPaths);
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
}
