//! Nectar Drop — Apple-inspired nearby file sharing for Windows 11 built on LocalSend v2.2.

pub mod client;
pub mod discovery;
pub mod metrics;
pub mod protocol;
pub mod security;
pub mod server;

use crate::nectar_drop::client::send_files_to_peer;
use crate::nectar_drop::discovery::{now_ms, DiscoveryWorker, PeerRegistry};
use crate::nectar_drop::protocol::{
    DeviceType, DiscoveredPeer, IncomingTransferPrompt, RegisterRequest, TransferSnapshot,
    TransportProtocol, DEFAULT_MULTICAST_ADDR, DEFAULT_PORT, PROTOCOL_VERSION,
};
use crate::nectar_drop::security::{
    generate_random_hex, TransferLimits, TrustedDevice, TrustedDeviceStore,
};
use crate::nectar_drop::server::{DropHttpServer, IncomingDecision, ServerEventSink, ServerSharedState};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tauri::{AppHandle, Emitter, State};

pub const EVENT_STATUS: &str = "nectar-drop://status";
pub const EVENT_PEERS: &str = "nectar-drop://peers";
pub const EVENT_INCOMING: &str = "nectar-drop://incoming";
pub const EVENT_TRANSFER: &str = "nectar-drop://transfer";

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NectarDropConfig {
    pub alias: String,
    pub port: u16,
    pub multicast_addr: String,
    pub download_dir: String,
    pub pin: Option<String>,
    pub discovery_timeout_secs: u64,
    pub limits: TransferLimits,
}

impl Default for NectarDropConfig {
    fn default() -> Self {
        let host = std::env::var("COMPUTERNAME")
            .or_else(|_| std::env::var("HOSTNAME"))
            .unwrap_or_else(|_| "Nectar PC".to_string());
        let downloads = std::env::var("USERPROFILE")
            .or_else(|_| std::env::var("HOME"))
            .map(|h| PathBuf::from(h).join("Downloads").join("Nectar Drop"))
            .unwrap_or_else(|_| std::env::temp_dir().join("Nectar Drop"));

        Self {
            alias: host,
            port: DEFAULT_PORT,
            multicast_addr: DEFAULT_MULTICAST_ADDR.to_string(),
            download_dir: downloads.to_string_lossy().to_string(),
            pin: None,
            discovery_timeout_secs: 120,
            limits: TransferLimits::default(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NectarDropStatus {
    pub enabled: bool,
    pub discovering: bool,
    pub alias: String,
    pub fingerprint: String,
    pub port: u16,
    pub protocol: TransportProtocol,
    pub download_dir: String,
    pub pin_protected: bool,
    pub peer_count: usize,
    pub trusted_count: usize,
}

struct TauriEventSink {
    app: AppHandle,
}

impl ServerEventSink for TauriEventSink {
    fn on_peers_updated(&self, peers: Vec<DiscoveredPeer>) {
        let _ = self.app.emit(EVENT_PEERS, peers);
    }

    fn on_incoming_prompt(&self, prompt: IncomingTransferPrompt) {
        let _ = self.app.emit(EVENT_INCOMING, prompt);
    }

    fn on_transfer_updated(&self, snapshot: TransferSnapshot) {
        let _ = self.app.emit(EVENT_TRANSFER, snapshot);
    }
}

struct ServiceInner {
    enabled: bool,
    config: NectarDropConfig,
    fingerprint: String,
    peers: Arc<Mutex<PeerRegistry>>,
    trusted: Arc<Mutex<TrustedDeviceStore>>,
    shared_server: Option<Arc<ServerSharedState>>,
    http_server: Option<DropHttpServer>,
    discovery_worker: Option<DiscoveryWorker>,
    outgoing_cancels: HashMap<String, Arc<AtomicBool>>,
}

/// Thread-safe Tauri managed state for Nectar Drop.
/// Always initializes in `enabled = false` (zero network or disk activity).
pub struct NectarDropState {
    inner: Mutex<ServiceInner>,
}

impl NectarDropState {
    pub fn new(trusted_store_path: Option<PathBuf>) -> Self {
        Self {
            inner: Mutex::new(ServiceInner {
                enabled: false,
                config: NectarDropConfig::default(),
                fingerprint: generate_random_hex(32),
                peers: Arc::new(Mutex::new(PeerRegistry::default())),
                trusted: Arc::new(Mutex::new(TrustedDeviceStore::load(trusted_store_path))),
                shared_server: None,
                http_server: None,
                discovery_worker: None,
                outgoing_cancels: HashMap::new(),
            }),
        }
    }

    pub fn status(&self) -> NectarDropStatus {
        let guard = self.inner.lock().unwrap();
        let peer_count = {
            let t = guard.trusted.lock().unwrap();
            guard.peers.lock().unwrap().list(&t).len()
        };
        let trusted_count = guard.trusted.lock().unwrap().list().len();
        NectarDropStatus {
            enabled: guard.enabled,
            discovering: guard.discovery_worker.is_some(),
            alias: guard.config.alias.clone(),
            fingerprint: guard.fingerprint.clone(),
            port: guard
                .http_server
                .as_ref()
                .map(|s| s.bound_port())
                .unwrap_or(guard.config.port),
            protocol: TransportProtocol::Http,
            download_dir: guard.config.download_dir.clone(),
            pin_protected: guard
                .config
                .pin
                .as_ref()
                .map(|p| !p.is_empty())
                .unwrap_or(false),
            peer_count,
            trusted_count,
        }
    }

    pub fn enable(&self, app: AppHandle) -> Result<NectarDropStatus, String> {
        let mut guard = self.inner.lock().unwrap();
        if guard.enabled {
            drop(guard);
            return Ok(self.status());
        }

        let self_info = RegisterRequest {
            alias: guard.config.alias.clone(),
            version: PROTOCOL_VERSION.to_string(),
            device_model: Some("Windows 11".to_string()),
            device_type: Some(DeviceType::Desktop),
            fingerprint: guard.fingerprint.clone(),
            port: guard.config.port,
            protocol: TransportProtocol::Http,
            download: false,
        };

        let shared = Arc::new(ServerSharedState::new(
            self_info,
            PathBuf::from(&guard.config.download_dir),
            guard.config.pin.clone(),
            guard.config.limits.clone(),
            Arc::clone(&guard.peers),
            Arc::clone(&guard.trusted),
        ));

        let sink: Arc<dyn ServerEventSink> = Arc::new(TauriEventSink { app: app.clone() });
        let server = DropHttpServer::start(guard.config.port, Arc::clone(&shared), sink)?;
        guard.shared_server = Some(shared);
        guard.http_server = Some(server);
        guard.enabled = true;
        drop(guard);

        let status = self.status();
        let _ = app.emit(EVENT_STATUS, &status);
        Ok(status)
    }

    pub fn disable(&self, app: Option<&AppHandle>) -> NectarDropStatus {
        let mut guard = self.inner.lock().unwrap();
        if let Some(mut worker) = guard.discovery_worker.take() {
            worker.stop();
        }
        for flag in guard.outgoing_cancels.values() {
            flag.store(true, Ordering::SeqCst);
        }
        guard.outgoing_cancels.clear();

        if let Some(mut server) = guard.http_server.take() {
            server.stop();
        }
        guard.shared_server = None;
        guard.peers.lock().unwrap().clear();
        guard.enabled = false;
        drop(guard);

        let status = self.status();
        if let Some(a) = app {
            let _ = a.emit(EVENT_STATUS, &status);
            let _ = a.emit(EVENT_PEERS, Vec::<DiscoveredPeer>::new());
        }
        status
    }

    pub fn start_discovery(&self, app: AppHandle) -> Result<NectarDropStatus, String> {
        let mut guard = self.inner.lock().unwrap();
        if !guard.enabled {
            return Err("Nectar Drop is disabled. Enable it before starting discovery.".to_string());
        }
        if guard.discovery_worker.is_some() {
            drop(guard);
            return Ok(self.status());
        }

        let port = guard
            .http_server
            .as_ref()
            .map(|s| s.bound_port())
            .unwrap_or(guard.config.port);
        let self_info = RegisterRequest {
            alias: guard.config.alias.clone(),
            version: PROTOCOL_VERSION.to_string(),
            device_model: Some("Windows 11".to_string()),
            device_type: Some(DeviceType::Desktop),
            fingerprint: guard.fingerprint.clone(),
            port,
            protocol: TransportProtocol::Http,
            download: false,
        };
        let app_c = app.clone();
        let worker = DiscoveryWorker::start(
            self_info,
            guard.config.multicast_addr.clone(),
            guard.config.port,
            Duration::from_secs(guard.config.discovery_timeout_secs.clamp(15, 600)),
            Arc::clone(&guard.peers),
            Arc::clone(&guard.trusted),
            move |peers| {
                let _ = app_c.emit(EVENT_PEERS, peers);
            },
        )?;
        guard.discovery_worker = Some(worker);
        drop(guard);

        let status = self.status();
        let _ = app.emit(EVENT_STATUS, &status);
        Ok(status)
    }

    pub fn stop_discovery(&self, app: Option<&AppHandle>) -> NectarDropStatus {
        let mut guard = self.inner.lock().unwrap();
        if let Some(mut worker) = guard.discovery_worker.take() {
            worker.stop();
        }
        drop(guard);

        let status = self.status();
        if let Some(a) = app {
            let _ = a.emit(EVENT_STATUS, &status);
        }
        status
    }
}

impl Default for NectarDropState {
    fn default() -> Self {
        Self::new(None)
    }
}

#[tauri::command]
pub fn nectar_drop_status(state: State<'_, NectarDropState>) -> NectarDropStatus {
    state.status()
}

#[tauri::command]
pub fn nectar_drop_enable(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> Result<NectarDropStatus, String> {
    state.enable(app)
}

#[tauri::command]
pub fn nectar_drop_disable(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> NectarDropStatus {
    state.disable(Some(&app))
}

#[tauri::command]
pub fn nectar_drop_start_discovery(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> Result<NectarDropStatus, String> {
    state.start_discovery(app)
}

#[tauri::command]
pub fn nectar_drop_stop_discovery(
    app: AppHandle,
    state: State<'_, NectarDropState>,
) -> NectarDropStatus {
    state.stop_discovery(Some(&app))
}

#[tauri::command]
pub fn nectar_drop_get_peers(state: State<'_, NectarDropState>) -> Vec<DiscoveredPeer> {
    let guard = state.inner.lock().unwrap();
    let t = guard.trusted.lock().unwrap();
    guard.peers.lock().unwrap().list(&t)
}

#[tauri::command]
pub fn nectar_drop_send_files(
    app: AppHandle,
    state: State<'_, NectarDropState>,
    peer_fingerprint: String,
    file_paths: Vec<String>,
    pin: Option<String>,
) -> Result<String, String> {
    let (self_info, peer, limits, cancel_flag, job_id) = {
        let mut guard = state.inner.lock().unwrap();
        if !guard.enabled {
            return Err("Nectar Drop is disabled".to_string());
        }
        let peer = guard
            .peers
            .lock()
            .unwrap()
            .get(&peer_fingerprint)
            .ok_or_else(|| "Target device is no longer available".to_string())?;
        let port = guard
            .http_server
            .as_ref()
            .map(|s| s.bound_port())
            .unwrap_or(guard.config.port);
        let self_info = RegisterRequest {
            alias: guard.config.alias.clone(),
            version: PROTOCOL_VERSION.to_string(),
            device_model: Some("Windows 11".to_string()),
            device_type: Some(DeviceType::Desktop),
            fingerprint: guard.fingerprint.clone(),
            port,
            protocol: TransportProtocol::Http,
            download: false,
        };
        let cancel_flag = Arc::new(AtomicBool::new(false));
        let job_id = generate_random_hex(12);
        guard
            .outgoing_cancels
            .insert(job_id.clone(), Arc::clone(&cancel_flag));
        (self_info, peer, guard.config.limits.clone(), cancel_flag, job_id)
    };

    let paths: Vec<PathBuf> = file_paths.into_iter().map(PathBuf::from).collect();
    let app_c = app.clone();
    std::thread::Builder::new()
        .name("nectar-drop-sender".to_string())
        .spawn(move || {
            let _ = send_files_to_peer(
                &self_info,
                &peer,
                &paths,
                pin.as_deref(),
                &limits,
                cancel_flag,
                move |snapshot| {
                    let _ = app_c.emit(EVENT_TRANSFER, snapshot);
                },
            );
        })
        .map_err(|e| format!("failed to spawn sender thread: {}", e))?;

    Ok(job_id)
}

#[tauri::command]
pub fn nectar_drop_respond_incoming(
    state: State<'_, NectarDropState>,
    session_id: String,
    accepted: bool,
    accepted_file_ids: Option<Vec<String>>,
    trust_device: bool,
    auto_accept_future: bool,
) -> Result<bool, String> {
    let guard = state.inner.lock().unwrap();
    let Some(shared) = guard.shared_server.as_ref() else {
        return Err("Nectar Drop is disabled".to_string());
    };
    Ok(shared.respond_incoming(
        &session_id,
        IncomingDecision {
            accepted,
            accepted_file_ids,
            trust_device,
            auto_accept_future,
        },
    ))
}

#[tauri::command]
pub fn nectar_drop_cancel_transfer(
    app: AppHandle,
    state: State<'_, NectarDropState>,
    session_id: String,
) -> Result<bool, String> {
    let mut guard = state.inner.lock().unwrap();
    if let Some(flag) = guard.outgoing_cancels.remove(&session_id) {
        flag.store(true, Ordering::SeqCst);
        return Ok(true);
    }
    if let Some(shared) = guard.shared_server.as_ref() {
        if let Some(snap) = shared.cancel_active_session(&session_id) {
            let _ = app.emit(EVENT_TRANSFER, snap);
            return Ok(true);
        }
    }
    Ok(false)
}

#[tauri::command]
pub fn nectar_drop_list_trusted(state: State<'_, NectarDropState>) -> Vec<TrustedDevice> {
    let guard = state.inner.lock().unwrap();
    guard.trusted.lock().unwrap().list()
}

#[tauri::command]
pub fn nectar_drop_trust_device(
    state: State<'_, NectarDropState>,
    fingerprint: String,
    alias: String,
    device_model: Option<String>,
    auto_accept: bool,
) -> Result<Vec<TrustedDevice>, String> {
    let guard = state.inner.lock().unwrap();
    let mut t = guard.trusted.lock().unwrap();
    t.upsert(TrustedDevice {
        fingerprint,
        alias,
        device_model,
        auto_accept,
        added_at_ms: now_ms(),
    })?;
    Ok(t.list())
}

#[tauri::command]
pub fn nectar_drop_untrust_device(
    state: State<'_, NectarDropState>,
    fingerprint: String,
) -> Result<Vec<TrustedDevice>, String> {
    let guard = state.inner.lock().unwrap();
    let mut t = guard.trusted.lock().unwrap();
    t.remove(&fingerprint)?;
    Ok(t.list())
}

#[tauri::command]
pub fn nectar_drop_set_config(
    state: State<'_, NectarDropState>,
    alias: Option<String>,
    download_dir: Option<String>,
    pin: Option<String>,
) -> Result<NectarDropStatus, String> {
    {
        let mut guard = state.inner.lock().unwrap();
        if let Some(a) = alias {
            guard.config.alias = discovery::sanitize_alias(&a);
        }
        if let Some(dir) = download_dir {
            guard.config.download_dir = dir;
        }
        guard.config.pin = pin.filter(|p| !p.trim().is_empty());

        if let Some(shared) = guard.shared_server.as_ref() {
            shared.self_info.lock().unwrap().alias = guard.config.alias.clone();
            *shared.download_dir.lock().unwrap() = PathBuf::from(&guard.config.download_dir);
            *shared.pin.lock().unwrap() = guard.config.pin.clone();
        }
    }
    Ok(state.status())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn service_starts_disabled_with_zero_peers() {
        let state = NectarDropState::new(None);
        let status = state.status();
        assert!(!status.enabled);
        assert!(!status.discovering);
        assert_eq!(status.peer_count, 0);
        assert_eq!(status.port, DEFAULT_PORT);
    }
}
