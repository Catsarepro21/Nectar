//! Clean-room external NekoDrop named-pipe IPC client (`\\.\pipe\nekodrop`).
//!
//! Licensing & architectural boundary:
//! - NekoDrop (`https://github.com/zheznanohana/nekodrop`) is GPL-2.0-only, whereas
//!   Nectar is GPL-3.0-only. NekoDrop MUST remain a separate user-installed service.
//! - Zero GPL-2.0 code is copied here. This module is a clean-room NDJSON IPC client
//!   written strictly against NekoDrop's documented named-pipe interface (`docs/CLIENT.md`
//!   and the live `\\.\pipe\nekodrop` NDJSON control contract).
//! - Nectar NEVER installs drivers, replaces Wi-Fi drivers, elevates privileges, or
//!   modifies system networking.

use crate::nectar_drop::discovery::{now_ms, sanitize_alias};
use crate::nectar_drop::metrics::TransferMetrics;
use crate::nectar_drop::protocol::{
    guess_mime_type, DeviceType, DiscoveredPeer, DropProviderKind, FileMetadata,
    FileTransferProgress, IncomingTransferPrompt, ShareProtocol, TransferDirection,
    TransferSnapshot, TransferStatus, TransportProtocol,
};
use crate::nectar_drop::security::validate_filename;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::io::{self, BufRead, BufReader, Read, Write};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::{self, JoinHandle};
use std::time::Instant;

/// Canonical local Windows named-pipe path exposed by NekoDropService.
pub const NEKODROP_PIPE_PATH: &str = r"\\.\pipe\nekodrop";

/// Hard upper bound per NDJSON line read from the named pipe (prevents unbounded buffers).
pub const MAX_PIPE_LINE_BYTES: usize = 64 * 1024;

/// Maximum nearby peers retained from NekoDrop in memory.
pub const MAX_NEKODROP_PEERS: usize = 64;

/// Live status of the external NekoDrop named-pipe integration.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct NekoDropBridgeStatus {
    pub enabled: bool,
    pub connected: bool,
    pub service_state: String,
    pub network_mode: Option<String>,
    pub detected_card: Option<String>,
    /// `true` once the connected pipe emits `devices`/`request`/`progress`/`finished` events
    /// (per `docs/CLIENT.md` Section 5); `false` if connected to a radio-supervisor-only service build.
    pub transfer_ipc_supported: bool,
    pub supported_protocols: Vec<ShareProtocol>,
    pub last_error: Option<String>,
}

impl Default for NekoDropBridgeStatus {
    fn default() -> Self {
        Self {
            enabled: false,
            connected: false,
            service_state: "disconnected".to_string(),
            network_mode: None,
            detected_card: None,
            transfer_ipc_supported: false,
            supported_protocols: vec![
                ShareProtocol::AirDrop,
                ShareProtocol::QuickShare,
                ShareProtocol::AndroidMta,
                ShareProtocol::XiaomiShare,
                ShareProtocol::HuaweiShare,
            ],
            last_error: None,
        }
    }
}

/// Validates that a named-pipe path is strictly a local NekoDrop pipe (no remote UNC or traversal).
pub fn validate_local_pipe_path(pipe_path: &str) -> Result<(), String> {
    if !pipe_path.starts_with(r"\\.\pipe\") {
        return Err("Only local Windows named pipes (\\\\.\\pipe\\...) are permitted".to_string());
    }
    let name = &pipe_path[r"\\.\pipe\".len()..];
    if name.is_empty()
        || name.len() > 64
        || name.contains('\\')
        || name.contains('/')
        || name.contains("..")
        || !name
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '-' || c == '_')
    {
        return Err("Invalid named-pipe name".to_string());
    }
    if !name.eq_ignore_ascii_case("nekodrop") && !name.to_ascii_lowercase().starts_with("nekodrop-")
    {
        return Err("Named pipe must target nekodrop service".to_string());
    }
    Ok(())
}

pub trait NekoDropEventSink: Send + Sync + 'static {
    fn on_bridge_status(&self, status: NekoDropBridgeStatus);
    fn on_peers(&self, peers: Vec<DiscoveredPeer>);
    fn on_incoming_prompt(&self, prompt: IncomingTransferPrompt);
    fn on_transfer(&self, snapshot: TransferSnapshot);
}

pub trait PipeStreamPair: Send {
    fn split_io(self: Box<Self>) -> (Box<dyn Read + Send>, Box<dyn Write + Send>);
}

struct TrackedTransfer {
    direction: TransferDirection,
    peer_alias: String,
    peer_fingerprint: String,
    peer_device_type: DeviceType,
    peer_device_model: Option<String>,
    share_protocol: ShareProtocol,
    files: Vec<FileTransferProgress>,
    total_bytes: u64,
    started_at_ms: u64,
    metrics: TransferMetrics,
}

/// Event-driven external NekoDrop IPC client (zero polling loops).
pub struct NekoDropClient {
    stop_flag: Arc<AtomicBool>,
    writer: Arc<Mutex<Option<Box<dyn Write + Send>>>>,
    status: Arc<Mutex<NekoDropBridgeStatus>>,
    peers: Arc<Mutex<Vec<DiscoveredPeer>>>,
    transfers: Arc<Mutex<HashMap<String, TrackedTransfer>>>,
    reader_handle: Option<JoinHandle<()>>,
}

impl NekoDropClient {
    #[cfg(windows)]
    pub fn connect_windows(
        pipe_path: &str,
        sink: Arc<dyn NekoDropEventSink>,
    ) -> Result<Self, String> {
        validate_local_pipe_path(pipe_path)?;
        let pair = open_windows_named_pipe(pipe_path)?;
        Self::from_stream_pair(Box::new(pair), sink)
    }

    #[cfg(not(windows))]
    pub fn connect_windows(
        pipe_path: &str,
        _sink: Arc<dyn NekoDropEventSink>,
    ) -> Result<Self, String> {
        validate_local_pipe_path(pipe_path)?;
        Err("NekoDrop Windows named-pipe service is only available on Windows 10/11".to_string())
    }

    pub fn from_stream_pair(
        pair: Box<dyn PipeStreamPair>,
        sink: Arc<dyn NekoDropEventSink>,
    ) -> Result<Self, String> {
        let (reader, writer) = pair.split_io();
        let stop_flag = Arc::new(AtomicBool::new(false));
        let writer_arc = Arc::new(Mutex::new(Some(writer)));
        let status = Arc::new(Mutex::new(NekoDropBridgeStatus {
            enabled: true,
            connected: true,
            service_state: "connected".to_string(),
            ..NekoDropBridgeStatus::default()
        }));
        let peers = Arc::new(Mutex::new(Vec::<DiscoveredPeer>::new()));
        let transfers = Arc::new(Mutex::new(HashMap::<String, TrackedTransfer>::new()));

        let mut client = Self {
            stop_flag: Arc::clone(&stop_flag),
            writer: Arc::clone(&writer_arc),
            status: Arc::clone(&status),
            peers: Arc::clone(&peers),
            transfers: Arc::clone(&transfers),
            reader_handle: None,
        };

        let _ = client.send_raw_json(&json!({ "do": "client-open" }));
        let _ = client.send_raw_json(&json!({ "do": "status" }));
        let _ = client.send_raw_json(&json!({ "do": "cards" }));

        let stop_c = Arc::clone(&stop_flag);
        let status_c = Arc::clone(&status);
        let peers_c = Arc::clone(&peers);
        let transfers_c = Arc::clone(&transfers);
        let sink_c = Arc::clone(&sink);

        let handle = thread::Builder::new()
            .name("nectar-drop-nekodrop-ipc".to_string())
            .spawn(move || {
                let mut buf_reader = BufReader::with_capacity(8192, reader);
                let mut line_buf = Vec::with_capacity(1024);

                while !stop_c.load(Ordering::Relaxed) {
                    line_buf.clear();
                    match read_bounded_line(&mut buf_reader, &mut line_buf, MAX_PIPE_LINE_BYTES) {
                        Ok(0) => break,
                        Ok(_) => {
                            if let Ok(line_str) = std::str::from_utf8(&line_buf) {
                                let trimmed = line_str.trim();
                                if !trimmed.is_empty() {
                                    handle_inbound_line(
                                        trimmed,
                                        &status_c,
                                        &peers_c,
                                        &transfers_c,
                                        &sink_c,
                                    );
                                }
                            }
                        }
                        Err(LineReadError::TooLong) => continue,
                        Err(LineReadError::Io) => break,
                    }
                }

                let final_status = {
                    let mut s = status_c.lock().unwrap();
                    s.connected = false;
                    if !stop_c.load(Ordering::Relaxed) {
                        s.service_state = "disconnected".to_string();
                    }
                    s.clone()
                };
                sink_c.on_bridge_status(final_status);
            })
            .map_err(|e| format!("failed to spawn NekoDrop IPC reader thread: {}", e))?;

        client.reader_handle = Some(handle);
        Ok(client)
    }

    pub fn status(&self) -> NekoDropBridgeStatus {
        self.status.lock().unwrap().clone()
    }

    pub fn peers(&self) -> Vec<DiscoveredPeer> {
        self.peers.lock().unwrap().clone()
    }

    pub fn set_panel_visible(&self, visible: bool) -> Result<(), String> {
        self.send_raw_json(&json!({ "do": "panel-visible", "on": visible }))
    }

    pub fn wake_discovery(&self) -> Result<(), String> {
        self.send_raw_json(&json!({ "do": "wake", "retry": false, "fromBle": false }))
    }

    pub fn send_files(
        &self,
        transfer_id: &str,
        peer: &DiscoveredPeer,
        file_paths: &[String],
    ) -> Result<(), String> {
        if file_paths.is_empty() {
            return Err("No files selected".to_string());
        }
        let mut files_prog = Vec::with_capacity(file_paths.len());
        let mut total_bytes: u64 = 0;
        for (idx, p) in file_paths.iter().enumerate() {
            let path = std::path::Path::new(p);
            let name = path
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("file")
                .to_string();
            let size = std::fs::metadata(path).map(|m| m.len()).unwrap_or(0);
            total_bytes = total_bytes.saturating_add(size);
            files_prog.push(FileTransferProgress {
                file_id: format!("nk-{}", idx),
                file_name: name,
                total_bytes: size,
                transferred_bytes: 0,
                status: TransferStatus::Connecting,
                saved_path: None,
                error: None,
            });
        }

        {
            let mut map = self.transfers.lock().unwrap();
            if map.len() >= 32 {
                map.clear();
            }
            map.insert(
                transfer_id.to_string(),
                TrackedTransfer {
                    direction: TransferDirection::Send,
                    peer_alias: peer.alias.clone(),
                    peer_fingerprint: peer.fingerprint.clone(),
                    peer_device_type: peer.device_type,
                    peer_device_model: peer.device_model.clone(),
                    share_protocol: peer.share_protocol,
                    files: files_prog,
                    total_bytes,
                    started_at_ms: now_ms(),
                    metrics: TransferMetrics::new(Instant::now()),
                },
            );
        }

        self.send_raw_json(&json!({
            "do": "send",
            "id": transfer_id,
            "device": peer.fingerprint,
            "protocol": peer.share_protocol,
            "files": file_paths,
        }))
    }

    pub fn answer_incoming(&self, session_id: &str, accept: bool) -> Result<(), String> {
        self.send_raw_json(&json!({
            "do": "answer",
            "id": session_id,
            "accept": accept,
        }))
    }

    pub fn cancel_transfer(&self, session_id: &str) -> Result<(), String> {
        self.transfers.lock().unwrap().remove(session_id);
        self.send_raw_json(&json!({
            "do": "cancel",
            "id": session_id,
        }))
    }

    pub fn send_raw_json(&self, value: &Value) -> Result<(), String> {
        let mut line = serde_json::to_string(value).map_err(|e| e.to_string())?;
        line.push('\n');
        let mut guard = self.writer.lock().unwrap();
        let Some(w) = guard.as_mut() else {
            return Err("NekoDrop pipe is closed".to_string());
        };
        w.write_all(line.as_bytes())
            .and_then(|_| w.flush())
            .map_err(|e| format!("failed to write to NekoDrop pipe: {}", e))
    }

    pub fn stop(&mut self) {
        if !self.stop_flag.swap(true, Ordering::SeqCst) {
            let _ = self.send_raw_json(&json!({ "do": "panel-visible", "on": false }));
        }
        *self.writer.lock().unwrap() = None;
        if let Some(h) = self.reader_handle.take() {
            let _ = h.join();
        }
        let mut s = self.status.lock().unwrap();
        s.enabled = false;
        s.connected = false;
        s.service_state = "disconnected".to_string();
    }
}

impl Drop for NekoDropClient {
    fn drop(&mut self) {
        self.stop();
    }
}

enum LineReadError {
    TooLong,
    Io,
}

fn read_bounded_line<R: BufRead>(
    reader: &mut R,
    out: &mut Vec<u8>,
    max_bytes: usize,
) -> Result<usize, LineReadError> {
    let mut total = 0usize;
    let mut overflow = false;
    loop {
        let available = match reader.fill_buf() {
            Ok(b) if b.is_empty() => return Ok(total),
            Ok(b) => b,
            Err(e) if e.kind() == io::ErrorKind::Interrupted => continue,
            Err(_) => return Err(LineReadError::Io),
        };
        if let Some(nl) = available.iter().position(|&b| b == b'\n') {
            let take = nl + 1;
            if !overflow && total + take <= max_bytes {
                out.extend_from_slice(&available[..take]);
                total += take;
            } else {
                overflow = true;
            }
            reader.consume(take);
            return if overflow {
                Err(LineReadError::TooLong)
            } else {
                Ok(total)
            };
        } else {
            let len = available.len();
            if !overflow && total + len <= max_bytes {
                out.extend_from_slice(available);
                total += len;
            } else {
                overflow = true;
            }
            reader.consume(len);
        }
    }
}

fn handle_inbound_line(
    line: &str,
    status: &Arc<Mutex<NekoDropBridgeStatus>>,
    peers: &Arc<Mutex<Vec<DiscoveredPeer>>>,
    transfers: &Arc<Mutex<HashMap<String, TrackedTransfer>>>,
    sink: &Arc<dyn NekoDropEventSink>,
) {
    let Ok(val) = serde_json::from_str::<Value>(line) else {
        return;
    };
    let Some(event) = val.get("event").and_then(|v| v.as_str()) else {
        return;
    };

    match event {
        "state" => {
            let snap = {
                let mut s = status.lock().unwrap();
                if let Some(st) = val.get("state").and_then(|v| v.as_str()) {
                    s.service_state = st.to_string();
                }
                if let Some(mode) = val.get("mode").and_then(|v| v.as_str()) {
                    s.network_mode = Some(mode.to_string());
                }
                if let Some(card) = val.get("card").and_then(|v| v.as_str()) {
                    s.detected_card = Some(card.to_string());
                }
                s.clone()
            };
            sink.on_bridge_status(snap);
        }

        "cards" => {
            if let Some(arr) = val.get("candidates").and_then(|v| v.as_array()) {
                if let Some(first) = arr.first() {
                    let label = first
                        .get("name")
                        .or_else(|| first.get("model"))
                        .or_else(|| first.get("hw"))
                        .and_then(|v| v.as_str())
                        .map(|s| s.to_string());
                    if let Some(card_name) = label {
                        let snap = {
                            let mut s = status.lock().unwrap();
                            s.detected_card = Some(card_name);
                            s.clone()
                        };
                        sink.on_bridge_status(snap);
                    }
                }
            }
        }

        "devices" => {
            {
                let mut s = status.lock().unwrap();
                if !s.transfer_ipc_supported {
                    s.transfer_ipc_supported = true;
                    sink.on_bridge_status(s.clone());
                }
            }
            let Some(arr) = val.get("devices").and_then(|v| v.as_array()) else {
                return;
            };
            let mut parsed = Vec::with_capacity(arr.len().min(MAX_NEKODROP_PEERS));
            let now = now_ms();
            for item in arr.iter().take(MAX_NEKODROP_PEERS) {
                let id = item
                    .get("id")
                    .or_else(|| item.get("fingerprint"))
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .trim();
                if id.is_empty() {
                    continue;
                }
                let alias = sanitize_alias(
                    item.get("name")
                        .or_else(|| item.get("alias"))
                        .and_then(|v| v.as_str())
                        .unwrap_or("Nearby Device"),
                );
                let model = item
                    .get("model")
                    .or_else(|| item.get("deviceModel"))
                    .and_then(|v| v.as_str())
                    .map(|s| sanitize_alias(s));
                let share_protocol =
                    ShareProtocol::from_nekodrop_tag(item.get("protocol").and_then(|v| v.as_str()));
                let device_type = infer_device_type(model.as_deref(), &alias);

                parsed.push(DiscoveredPeer {
                    fingerprint: id.to_string(),
                    alias,
                    version: "nekodrop".to_string(),
                    device_model: model,
                    device_type,
                    ip: item
                        .get("ip")
                        .and_then(|v| v.as_str())
                        .unwrap_or("awdl0")
                        .to_string(),
                    port: 8771,
                    protocol: TransportProtocol::Https,
                    download: false,
                    trusted: item
                        .get("trusted")
                        .and_then(|v| v.as_bool())
                        .unwrap_or(false),
                    last_seen_ms: now,
                    provider: DropProviderKind::NekoDrop,
                    share_protocol,
                });
            }
            *peers.lock().unwrap() = parsed.clone();
            sink.on_peers(parsed);
        }

        "request" => {
            let Some(id) = val.get("id").and_then(|v| v.as_str()) else {
                return;
            };
            let sender_alias = sanitize_alias(
                val.get("sender")
                    .and_then(|v| v.as_str())
                    .unwrap_or("Nearby Device"),
            );
            let share_protocol =
                ShareProtocol::from_nekodrop_tag(val.get("protocol").and_then(|v| v.as_str()));
            let mut files = Vec::new();
            let mut total_bytes: u64 = 0;

            if let Some(arr) = val.get("files").and_then(|v| v.as_array()) {
                for (idx, item) in arr.iter().take(500).enumerate() {
                    let raw_name = item
                        .get("name")
                        .or_else(|| item.get("fileName"))
                        .or_else(|| item.as_str().map(|_| item))
                        .and_then(|v| v.as_str())
                        .unwrap_or("");
                    let Ok(safe_name) = validate_filename(raw_name) else {
                        return;
                    };
                    let size = item.get("size").and_then(|v| v.as_u64()).unwrap_or(0);
                    total_bytes = total_bytes.saturating_add(size);
                    files.push(FileMetadata {
                        id: format!("nk-in-{}", idx),
                        file_type: guess_mime_type(&safe_name),
                        file_name: safe_name,
                        size,
                        sha256: None,
                        preview: None,
                        metadata: None,
                    });
                }
            }
            if files.is_empty() {
                return;
            }

            {
                let mut s = status.lock().unwrap();
                if !s.transfer_ipc_supported {
                    s.transfer_ipc_supported = true;
                    sink.on_bridge_status(s.clone());
                }
            }

            let file_progs: Vec<FileTransferProgress> = files
                .iter()
                .map(|f| FileTransferProgress {
                    file_id: f.id.clone(),
                    file_name: f.file_name.clone(),
                    total_bytes: f.size,
                    transferred_bytes: 0,
                    status: TransferStatus::PendingConfirmation,
                    saved_path: None,
                    error: None,
                })
                .collect();

            transfers.lock().unwrap().insert(
                id.to_string(),
                TrackedTransfer {
                    direction: TransferDirection::Receive,
                    peer_alias: sender_alias.clone(),
                    peer_fingerprint: val
                        .get("senderId")
                        .and_then(|v| v.as_str())
                        .unwrap_or(id)
                        .to_string(),
                    peer_device_type: infer_device_type(None, &sender_alias),
                    peer_device_model: val
                        .get("model")
                        .and_then(|v| v.as_str())
                        .map(|s| sanitize_alias(s)),
                    share_protocol,
                    files: file_progs,
                    total_bytes,
                    started_at_ms: now_ms(),
                    metrics: TransferMetrics::new(Instant::now()),
                },
            );

            sink.on_incoming_prompt(IncomingTransferPrompt {
                session_id: id.to_string(),
                sender_alias,
                sender_ip: "awdl0".to_string(),
                sender_fingerprint: val
                    .get("senderId")
                    .and_then(|v| v.as_str())
                    .unwrap_or(id)
                    .to_string(),
                sender_device_type: DeviceType::Mobile,
                sender_device_model: val
                    .get("model")
                    .and_then(|v| v.as_str())
                    .map(|s| sanitize_alias(s)),
                is_trusted: false,
                peer_authenticated: false,
                total_bytes,
                files,
                received_at_ms: now_ms(),
                provider: DropProviderKind::NekoDrop,
                share_protocol,
            });
        }

        "progress" => {
            let Some(id) = val.get("id").and_then(|v| v.as_str()) else {
                return;
            };
            let done = val.get("done").and_then(|v| v.as_u64()).unwrap_or(0);
            let total = val.get("total").and_then(|v| v.as_u64()).unwrap_or(0);

            let snap = {
                let mut map = transfers.lock().unwrap();
                let entry = map
                    .entry(id.to_string())
                    .or_insert_with(|| TrackedTransfer {
                        direction: TransferDirection::Send,
                        peer_alias: "Nearby Device".to_string(),
                        peer_fingerprint: id.to_string(),
                        peer_device_type: DeviceType::Mobile,
                        peer_device_model: None,
                        share_protocol: ShareProtocol::AirDrop,
                        files: vec![],
                        total_bytes: total,
                        started_at_ms: now_ms(),
                        metrics: TransferMetrics::new(Instant::now()),
                    });
                if total > 0 {
                    entry.total_bytes = total;
                }
                let now = Instant::now();
                let bps = entry.metrics.record(done, now);
                let eta = entry.metrics.eta_seconds(done, entry.total_bytes);
                for f in &mut entry.files {
                    f.status = TransferStatus::Transferring;
                }
                TransferSnapshot {
                    session_id: id.to_string(),
                    remote_session_id: Some(id.to_string()),
                    direction: entry.direction,
                    peer_alias: entry.peer_alias.clone(),
                    peer_fingerprint: entry.peer_fingerprint.clone(),
                    peer_device_type: entry.peer_device_type,
                    peer_device_model: entry.peer_device_model.clone(),
                    status: TransferStatus::Transferring,
                    files: entry.files.clone(),
                    total_bytes: entry.total_bytes,
                    transferred_bytes: done,
                    bytes_per_second: bps,
                    eta_seconds: eta,
                    started_at_ms: entry.started_at_ms,
                    error: None,
                    provider: DropProviderKind::NekoDrop,
                    share_protocol: entry.share_protocol,
                }
            };
            sink.on_transfer(snap);
        }

        "finished" => {
            let Some(id) = val.get("id").and_then(|v| v.as_str()) else {
                return;
            };
            let ok = val.get("ok").and_then(|v| v.as_bool()).unwrap_or(false);
            let saved_path = val
                .get("path")
                .and_then(|v| v.as_str())
                .map(|s| s.to_string());
            let reason = val
                .get("reason")
                .and_then(|v| v.as_str())
                .map(|s| s.to_string());

            if let Some(mut entry) = transfers.lock().unwrap().remove(id) {
                let final_status = if ok {
                    TransferStatus::Completed
                } else if reason.as_deref() == Some("cancelled") {
                    TransferStatus::Cancelled
                } else {
                    TransferStatus::Failed
                };
                for f in &mut entry.files {
                    f.status = final_status;
                    if ok {
                        f.transferred_bytes = f.total_bytes;
                        f.saved_path = saved_path.clone();
                    }
                }
                let snap = TransferSnapshot {
                    session_id: id.to_string(),
                    remote_session_id: Some(id.to_string()),
                    direction: entry.direction,
                    peer_alias: entry.peer_alias,
                    peer_fingerprint: entry.peer_fingerprint,
                    peer_device_type: entry.peer_device_type,
                    peer_device_model: entry.peer_device_model,
                    status: final_status,
                    files: entry.files,
                    total_bytes: entry.total_bytes,
                    transferred_bytes: if ok { entry.total_bytes } else { 0 },
                    bytes_per_second: entry.metrics.bytes_per_second(),
                    eta_seconds: if ok { Some(0.0) } else { None },
                    started_at_ms: entry.started_at_ms,
                    error: if ok {
                        None
                    } else {
                        reason.or(Some("Transfer failed".into()))
                    },
                    provider: DropProviderKind::NekoDrop,
                    share_protocol: entry.share_protocol,
                };
                sink.on_transfer(snap);
            }
        }

        _ => {}
    }
}

fn infer_device_type(model: Option<&str>, alias: &str) -> DeviceType {
    let text = format!("{} {}", model.unwrap_or(""), alias).to_ascii_lowercase();
    if text.contains("mac")
        || text.contains("windows")
        || text.contains("pc")
        || text.contains("desktop")
    {
        DeviceType::Desktop
    } else {
        DeviceType::Mobile
    }
}

/// Probes whether the local NekoDrop named pipe exists without modifying system state or
/// requiring extra Windows crate features.
pub fn probe_nekodrop_pipe(pipe_path: &str) -> Result<bool, String> {
    validate_local_pipe_path(pipe_path)?;
    #[cfg(windows)]
    {
        Ok(std::path::Path::new(pipe_path).exists())
    }
    #[cfg(not(windows))]
    {
        Ok(false)
    }
}

#[cfg(windows)]
struct WindowsNamedPipePair {
    reader: std::fs::File,
    writer: std::fs::File,
}

#[cfg(windows)]
impl PipeStreamPair for WindowsNamedPipePair {
    fn split_io(self: Box<Self>) -> (Box<dyn Read + Send>, Box<dyn Write + Send>) {
        (Box::new(self.reader), Box::new(self.writer))
    }
}

#[cfg(windows)]
fn open_windows_named_pipe(pipe_path: &str) -> Result<WindowsNamedPipePair, String> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows::Win32::Storage::FileSystem::{SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT};

    let file = std::fs::OpenOptions::new()
        .read(true)
        .write(true)
        .security_qos_flags(SECURITY_SQOS_PRESENT.0 | SECURITY_IDENTIFICATION.0)
        .open(pipe_path)
        .map_err(|e| {
            format!(
                "Cannot connect to NekoDrop service at {} ({}). Install and start NekoDrop from official GitHub Releases first.",
                pipe_path, e
            )
        })?;
    let writer = file
        .try_clone()
        .map_err(|e| format!("failed to clone NekoDrop pipe handle: {}", e))?;
    Ok(WindowsNamedPipePair {
        reader: file,
        writer,
    })
}
