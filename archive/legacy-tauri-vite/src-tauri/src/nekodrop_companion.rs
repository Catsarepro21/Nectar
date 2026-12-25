//! Bounded, one-shot IPC to the opt-in user-session companion only.
//! Never connects directly to the privileged radio service. File handoff requires native confirmation.
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::os::windows::io::AsRawHandle;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::Mutex;
use std::time::{Duration, Instant};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::windows::named_pipe::ClientOptions;
use windows::core::PCWSTR;
use windows::Win32::Foundation::{CloseHandle, FILETIME, HANDLE};
use windows::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, Thread32First, Thread32Next, TH32CS_SNAPTHREAD, THREADENTRY32,
};
use windows::Win32::System::JobObjects::{
    AssignProcessToJobObject, CreateJobObjectW, JobObjectExtendedLimitInformation,
    SetInformationJobObject, JOBOBJECT_EXTENDED_LIMIT_INFORMATION,
    JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
};
use windows::Win32::System::Threading::{
    GetCurrentProcess, GetProcessTimes, OpenThread, ResumeThread, CREATE_NO_WINDOW,
    CREATE_SUSPENDED, THREAD_SUSPEND_RESUME,
};
const PIPE: &str = r"\\.\pipe\nekodrop-nectar-v1";
const MAX_RESPONSE: usize = 65536;
const MAX_REQUEST: usize = 32 * 1024;
const MAX_HANDOFF_FILES: usize = 50;
const STOP_WAIT_TIMEOUT: Duration = Duration::from_millis(1500);
const ERROR_FILE_NOT_FOUND: i32 = 2;
const ERROR_PIPE_BUSY: i32 = 231;
const PIPE_OPEN_RETRY_BUDGET: Duration = Duration::from_millis(400);
const PIPE_OPEN_INITIAL_BACKOFF: Duration = Duration::from_millis(20);
const PIPE_OPEN_MAX_BACKOFF: Duration = Duration::from_millis(80);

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



struct JobHandle(HANDLE);
// SAFETY: Win32 Job Object handles are kernel objects safe to transfer across threads.
unsafe impl Send for JobHandle {}

impl Drop for JobHandle {
    fn drop(&mut self) {
        if !self.0.is_invalid() {
            unsafe {
                let _ = CloseHandle(self.0);
            }
        }
    }
}

struct ManagedProcess {
    child: Child,
    job: JobHandle,
}

struct ManagedState {
    process: Option<ManagedProcess>,
    last_start: Option<Instant>,
    conflict_strikes: u32,
    conflict_active: bool,
}

static MANAGED: Mutex<ManagedState> = Mutex::new(ManagedState {
    process: None,
    last_start: None,
    conflict_strikes: 0,
    conflict_active: false,
});
static MANUAL_DISCONNECTED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
static IPC_LOCK: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct WireSnapshot { ok: bool, version: u32, capabilities: Vec<String>, state: String, looking: bool, devices: Vec<Peer>, pending_incoming_count: u32 }
#[derive(Serialize, Deserialize)]
pub struct Peer { id: String, name: String, model: String, protocol: String, busy: bool, state: String, progress: f64 }
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CompanionSnapshot { state: String, looking: bool, devices: Vec<Peer>, pending_incoming_count: u32, send_to_supported: bool, send_files_supported: bool }
fn companion_candidate_paths(
    exe_dir: Option<&Path>,
    local_app_data: Option<&Path>,
    program_files: Option<&Path>,
    path_env: Option<&std::ffi::OsStr>,
) -> Vec<PathBuf> {
    let mut candidates = Vec::new();
    if let Some(dir) = exe_dir {
        candidates.push(dir.join("companion").join("nekodrop.exe"));
        candidates.push(dir.join("nekodrop.exe"));
    }
    if let Some(local) = local_app_data {
        candidates.push(local.join("Nectar").join("companion").join("nekodrop.exe"));
        candidates.push(local.join("Nectar").join("NekoDropCompanion").join("nekodrop.exe"));
        candidates.push(local.join("Programs").join("Nectar").join("companion").join("nekodrop.exe"));
        candidates.push(local.join("NekoDrop").join("nekodrop.exe"));
        let winget_pkgs = local.join("Microsoft").join("WinGet").join("Packages");
        if let Ok(entries) = std::fs::read_dir(&winget_pkgs) {
            for entry in entries.flatten().take(128) {
                let name = entry.file_name().to_string_lossy().to_ascii_lowercase();
                if name.contains("nekodrop") {
                    candidates.push(entry.path().join("nekodrop.exe"));
                }
            }
        }
    }
    if let Some(pf) = program_files {
        candidates.push(pf.join("Nectar").join("companion").join("nekodrop.exe"));
        candidates.push(pf.join("NekoDrop").join("nekodrop.exe"));
    }
    if let Some(raw_path) = path_env {
        for dir in std::env::split_paths(raw_path).take(64) {
            if !dir.as_os_str().is_empty() {
                candidates.push(dir.join("nekodrop.exe"));
            }
        }
    }
    candidates
}

fn find_companion_executable(
    exe_dir: Option<&Path>,
    local_app_data: Option<&Path>,
    program_files: Option<&Path>,
    path_env: Option<&std::ffi::OsStr>,
) -> Option<PathBuf> {
    companion_candidate_paths(exe_dir, local_app_data, program_files, path_env)
        .into_iter()
        .find(|p| p.is_file())
}

fn bundled_executable() -> Result<PathBuf, String> {
    let base = std::env::current_exe().map_err(|_| "Cannot locate Nectar")?;
    let exe_dir = base.parent();
    let local_app_data = std::env::var_os("LOCALAPPDATA").map(PathBuf::from);
    let program_files = std::env::var_os("ProgramFiles").map(PathBuf::from);
    let path_env = std::env::var_os("PATH");
    find_companion_executable(
        exe_dir,
        local_app_data.as_deref(),
        program_files.as_deref(),
        path_env.as_deref(),
    )
    .ok_or_else(|| {
        "NekoDrop companion is not installed. Download the complete Nectar package or place nekodrop.exe in your Nectar companion folder.".to_string()
    })
}

fn default_companion_install_dir() -> Result<PathBuf, String> {
    if let Some(local) = std::env::var_os("LOCALAPPDATA") {
        return Ok(PathBuf::from(local).join("Nectar").join("companion"));
    }
    let base = std::env::current_exe().map_err(|_| "Cannot locate Nectar")?;
    Ok(base
        .parent()
        .ok_or("Cannot locate Nectar directory")?
        .join("companion"))
}

fn create_kill_on_close_job() -> Result<JobHandle, String> {
    unsafe {
        let handle = CreateJobObjectW(None, PCWSTR::null())
            .map_err(|_| "Could not create NekoDrop job object".to_string())?;
        let job = JobHandle(handle);
        let mut info = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        SetInformationJobObject(
            job.0,
            JobObjectExtendedLimitInformation,
            &info as *const _ as *const std::ffi::c_void,
            std::mem::size_of::<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>() as u32,
        )
        .map_err(|_| "Could not configure NekoDrop job object".to_string())?;
        Ok(job)
    }
}

fn current_process_start_filetime() -> Result<u64, String> {
    unsafe {
        let mut creation = FILETIME::default();
        let mut exit = FILETIME::default();
        let mut kernel = FILETIME::default();
        let mut user = FILETIME::default();
        GetProcessTimes(
            GetCurrentProcess(),
            &mut creation,
            &mut exit,
            &mut kernel,
            &mut user,
        )
        .map_err(|_| "Could not read Nectar process start time".to_string())?;
        Ok(((creation.dwHighDateTime as u64) << 32) | (creation.dwLowDateTime as u64))
    }
}

fn resume_process_threads(pid: u32) -> Result<(), String> {
    unsafe {
        let snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0)
            .map_err(|_| "Could not enumerate NekoDrop threads".to_string())?;
        let mut resumed = false;
        let mut entry = THREADENTRY32 {
            dwSize: std::mem::size_of::<THREADENTRY32>() as u32,
            ..Default::default()
        };
        if Thread32First(snap, &mut entry).is_ok() {
            loop {
                if entry.th32OwnerProcessID == pid {
                    if let Ok(thread) = OpenThread(THREAD_SUSPEND_RESUME, false, entry.th32ThreadID)
                    {
                        let prev = ResumeThread(thread);
                        let _ = CloseHandle(thread);
                        if prev != u32::MAX {
                            resumed = true;
                        }
                    }
                }
                entry.dwSize = std::mem::size_of::<THREADENTRY32>() as u32;
                if Thread32Next(snap, &mut entry).is_err() {
                    break;
                }
            }
        }
        let _ = CloseHandle(snap);
        if resumed {
            Ok(())
        } else {
            Err("Could not resume bundled NekoDrop".into())
        }
    }
}

fn ensure_managed_started(manual: bool) -> Result<(), String> {
    if crate::state::SHUTTING_DOWN.load(std::sync::atomic::Ordering::Relaxed) {
        return Err("Nectar is shutting down".into());
    }
    let mut state = MANAGED.lock().map_err(|_| "NekoDrop launcher unavailable")?;
    if crate::state::SHUTTING_DOWN.load(std::sync::atomic::Ordering::Relaxed) {
        return Err("Nectar is shutting down".into());
    }
    if MANUAL_DISCONNECTED.load(std::sync::atomic::Ordering::Acquire) {
        return Err("NekoDrop is disconnected. Click Connect to retry.".into());
    }
    if manual {
        state.conflict_strikes = 0;
        state.conflict_active = false;
        if state.process.is_none() { state.last_start = None; }
    }
    let now = Instant::now();
    let child_status = if let Some(managed) = state.process.as_mut() {
        let child = &mut managed.child;
        Some(child.try_wait().map_err(|_| "Cannot check NekoDrop process".to_string())?)
    } else { None };
    match child_status {
        Some(None) => {
            crate::services::cloak_existing_nekodrop_drag_floats();
            if state.last_start.is_some_and(|t| now.saturating_duration_since(t) >= Duration::from_secs(6)) {
                return Err("Detected a non-bridged upstream NekoDrop companion that does not expose Nectar's local pipe. Use Nectar's bundled bridged companion (companion/nekodrop.exe) so AirDrop stays inside Nectar.".into());
            }
            return Ok(()); // Never kill a live child on a snapshot failure: it may be transferring files.
        }
        Some(Some(status)) => {
            let ran_for = state.last_start.map(|t| now.saturating_duration_since(t));
            state.process = None;
            if is_standalone_conflict_exit(status.code(), ran_for) {
                state.conflict_strikes = state.conflict_strikes.saturating_add(1);
                state.conflict_active = true;
            } else {
                state.conflict_active = false;
            }
        }
        None => {}
    }
    if !manual {
        let cooldown = if state.conflict_active { conflict_backoff_duration(state.conflict_strikes) } else { Duration::from_secs(30) };
        if state.last_start.is_some_and(|last| now.saturating_duration_since(last) < cooldown) {
            return Err(if state.conflict_active { STANDALONE_CONFLICT_ERROR } else { "NekoDrop is starting or another instance is running. Retry shortly." }.into());
        }
    }
    let executable = bundled_executable()?;
    let parent_start = current_process_start_filetime()?;
    let job = create_kill_on_close_job()?;
    state.last_start = Some(Instant::now());
    let mut child = Command::new(&executable)
        .arg("--nectar-bridge")
        .arg("--background")
        .arg("--nectar-managed-parent")
        .arg(std::process::id().to_string())
        .arg("--nectar-managed-parent-start")
        .arg(parent_start.to_string())
        .current_dir(executable.parent().ok_or("Missing companion directory")?)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .creation_flags(CREATE_NO_WINDOW.0 | CREATE_SUSPENDED.0)
        .spawn()
        .map_err(|_| "Could not start bundled NekoDrop".to_string())?;
    let process_handle = HANDLE(child.as_raw_handle());
    if unsafe { AssignProcessToJobObject(job.0, process_handle) }.is_err() {
        let _ = child.kill();
        let _ = child.wait();
        return Err("Could not bind bundled NekoDrop to job object".into());
    }
    if let Err(err) = resume_process_threads(child.id()) {
        let _ = child.kill();
        let _ = child.wait();
        return Err(err);
    }
    state.process = Some(ManagedProcess { child, job });
    state.conflict_active = false;
    Ok(())
}

/// Closes the managed Job Object, terminates and reaps the tracked companion process
/// within a bounded timeout, and resets the launch cooldown. Safe to call repeatedly
/// from shutdown hooks, console control handlers, and concurrent commands.
pub fn stop_managed() {
    let managed = {
        let mut state = MANAGED.lock().unwrap_or_else(|e| e.into_inner());
        state.last_start = None;
        state.conflict_strikes = 0;
        state.conflict_active = false;
        state.process.take()
    };
    if let Some(ManagedProcess { mut child, job }) = managed {
        // Dropping the JobHandle closes the Win32 Job Object and triggers
        // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE across the helper process tree.
        drop(job);
        let _ = child.kill();
        let deadline = Instant::now() + STOP_WAIT_TIMEOUT;
        loop {
            match child.try_wait() {
                Ok(Some(_)) | Err(_) => break,
                Ok(None) => {
                    if Instant::now() >= deadline {
                        break;
                    }
                    std::thread::sleep(Duration::from_millis(25));
                }
            }
        }
    }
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
                    PipeOpenErrorKind::NotFound => ExchangeError::Disconnected,
                    PipeOpenErrorKind::Other => ExchangeError::Io("NekoDrop companion connection failed".into()),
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
    if is_manual { MANUAL_DISCONNECTED.store(false, std::sync::atomic::Ordering::Release); }
    if MANUAL_DISCONNECTED.load(std::sync::atomic::Ordering::Acquire) { return Err("NekoDrop is disconnected. Click Connect to retry.".into()); }
    match exchange(json!({"do":"snapshot"})).await {
        Ok(raw) => {
            if let Ok(mut state) = MANAGED.lock() {
                state.conflict_strikes = 0;
                state.conflict_active = false;
            }
            parse_snapshot(raw)
        }
        Err(first) => {
            // Don't start a second client on protocol, timeout, or busy bridge failures.
            if !first.is_disconnected() {
                return Err(first.into_user_message());
            }
            tauri::async_runtime::spawn_blocking(move || ensure_managed_started(is_manual))
                .await.map_err(|_| "NekoDrop launcher failed".to_string())??;
            // The existing panel retry schedule handles cold startup; no new idle polling loop.
            Err("NekoDrop is starting. Reconnecting automatically.".into())
        }
    }
}
#[cfg(windows)]
#[tauri::command]
pub async fn companion_open_send() -> Result<(),String> {
    crate::services::cloak_existing_nekodrop_drag_floats();
    Ok(())
}
#[cfg(windows)]
#[tauri::command]
pub async fn companion_open_receive() -> Result<(),String> {
    crate::services::cloak_existing_nekodrop_drag_floats();
    Ok(())
}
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
#[tauri::command]
pub async fn companion_send_to(peer: String) -> Result<(),String> {
    if peer.is_empty() || peer.chars().count() > 256 || peer.chars().any(char::is_control) { return Err("Invalid peer".into()); }
    exchange(json!({"do":"send-to","peer":peer})).await.map(|_| ()).map_err(ExchangeError::into_user_message)
}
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
#[tauri::command]
pub async fn companion_disconnect() -> Result<(), String> {
    MANUAL_DISCONNECTED.store(true, std::sync::atomic::Ordering::Release);
    tauri::async_runtime::spawn_blocking(stop_managed)
        .await
        .map_err(|_| "Could not stop NekoDrop companion".to_string())?;
    Ok(())
}

#[tauri::command]
pub async fn companion_open_folder() -> Result<String, String> {
    let dir = default_companion_install_dir()?;
    std::fs::create_dir_all(&dir)
        .map_err(|_| "Could not create Nectar companion folder".to_string())?;
    Command::new("explorer.exe")
        .arg(&dir)
        .spawn()
        .map_err(|_| "Could not open companion folder".to_string())?;
    Ok(dir.to_string_lossy().into_owned())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::Ordering;

    static LIFECYCLE_TEST_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn stop_managed_resets_cooldown_and_is_idempotent() {
        MANUAL_DISCONNECTED.store(false, Ordering::SeqCst);
        let _guard = LIFECYCLE_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        crate::state::SHUTTING_DOWN.store(false, Ordering::SeqCst);
        {
            let mut state = MANAGED.lock().unwrap_or_else(|e| e.into_inner());
            state.process = None;
            state.last_start = Some(Instant::now());
        }
        let err = ensure_managed_started(false).unwrap_err();
        assert_eq!(
            err,
            "NekoDrop is starting or another instance is running. Retry shortly."
        );

        stop_managed();
        {
            let state = MANAGED.lock().unwrap_or_else(|e| e.into_inner());
            assert!(state.process.is_none());
            assert!(state.last_start.is_none());
        }

        // Repeated calls must remain idempotent and never deadlock or panic.
        stop_managed();
        stop_managed();
        {
            let state = MANAGED.lock().unwrap_or_else(|e| e.into_inner());
            assert!(state.process.is_none());
            assert!(state.last_start.is_none());
        }
    }

    #[test]
    fn ensure_managed_started_respects_shutting_down_flag() {
        let _guard = LIFECYCLE_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        stop_managed();
        crate::state::SHUTTING_DOWN.store(true, Ordering::SeqCst);
        let result = ensure_managed_started(false);
        crate::state::SHUTTING_DOWN.store(false, Ordering::SeqCst);
        assert_eq!(result.unwrap_err(), "Nectar is shutting down");
    }

    #[test]
    fn pipe_retry_distinguishes_busy_missing_and_denied() {
        assert_eq!(classify_pipe_open_error(&std::io::Error::from_raw_os_error(231)), PipeOpenErrorKind::Busy);
        assert_eq!(classify_pipe_open_error(&std::io::Error::from_raw_os_error(2)), PipeOpenErrorKind::NotFound);
        assert_eq!(classify_pipe_open_error(&std::io::Error::from_raw_os_error(5)), PipeOpenErrorKind::Other);
        assert_eq!(conflict_backoff_duration(4), Duration::from_secs(300));
        assert!(is_standalone_conflict_exit(Some(2), None));
        assert!(!ExchangeError::Busy.is_disconnected());
    }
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
    fn find_companion_executable_prefers_bundled_and_falls_back_to_install_dirs() {
        let unique = format!(
            "nectar-companion-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        );
        let root = std::env::temp_dir().join(unique);
        let exe_dir = root.join("app");
        let bundled = exe_dir.join("companion").join("nekodrop.exe");
        let local_app_data = root.join("local");
        let local_fallback = local_app_data
            .join("Nectar")
            .join("NekoDropCompanion")
            .join("nekodrop.exe");
        let path_dir = root.join("bin");
        let path_fallback = path_dir.join("nekodrop.exe");

        std::fs::create_dir_all(bundled.parent().unwrap()).unwrap();
        std::fs::create_dir_all(local_fallback.parent().unwrap()).unwrap();
        std::fs::create_dir_all(&path_dir).unwrap();

        // 1. Falls back to PATH when only PATH has nekodrop.exe
        std::fs::write(&path_fallback, b"stub").unwrap();
        let found_path = find_companion_executable(
            Some(&exe_dir),
            Some(&local_app_data),
            None,
            Some(path_dir.as_os_str()),
        );
        assert_eq!(found_path.as_deref(), Some(path_fallback.as_path()));

        // 2. LocalAppData install path beats PATH
        std::fs::write(&local_fallback, b"stub").unwrap();
        let found_local = find_companion_executable(
            Some(&exe_dir),
            Some(&local_app_data),
            None,
            Some(path_dir.as_os_str()),
        );
        assert_eq!(found_local.as_deref(), Some(local_fallback.as_path()));

        // 3. Bundled <exe_dir>/companion/nekodrop.exe wins over all fallbacks
        std::fs::write(&bundled, b"stub").unwrap();
        let found_bundled = find_companion_executable(
            Some(&exe_dir),
            Some(&local_app_data),
            None,
            Some(path_dir.as_os_str()),
        );
        assert_eq!(found_bundled.as_deref(), Some(bundled.as_path()));

        let _ = std::fs::remove_dir_all(&root);
    }
}
